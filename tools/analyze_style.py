"""Offline style analyzer & AI shadow-scorer for SpireStyleRecorder runs.

Reads recorded runs from `%LOCALAPPDATA%/SpireStyle/runs/*/steps.jsonl`, computes
human drafting/pathing/rest/shop statistics, optionally replays `frames/*.bin`
against installed SpireNet `.pt` checkpoints to score Human-vs-AI disagreements,
and writes a Chinese Markdown report.
"""
from __future__ import annotations

import argparse
import collections
import json
import os
import sys
from pathlib import Path
from typing import Any


def _default_runs_dir() -> Path:
    local = os.environ.get("LOCALAPPDATA")
    if local:
        return Path(local) / "SpireStyle" / "runs"
    return Path.home() / ".spirestyle" / "runs"


def _default_models_dir() -> Path:
    local = os.environ.get("LOCALAPPDATA")
    if local:
        return Path(local) / "SpireAdvisor" / "models"
    return Path.home() / ".spireadvisor" / "models"


def _default_out_path() -> Path:
    local = os.environ.get("LOCALAPPDATA")
    if local:
        return Path(local) / "SpireStyle" / "style_report.md"
    return Path.home() / ".spirestyle" / "style_report.md"


def _load_json(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    return json.loads(path.read_text(encoding="utf-8"))


def _load_jsonl(path: Path) -> list[dict[str, Any]]:
    if not path.is_file():
        return []
    rows: list[dict[str, Any]] = []
    with path.open("r", encoding="utf-8") as f:
        for line in f:
            s = line.strip()
            if s:
                rows.append(json.loads(s))
    return rows


def _write_jsonl(path: Path, rows: list[dict[str, Any]]) -> None:
    with path.open("w", encoding="utf-8") as f:
        for r in rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")


def _fmt_pct(num: float, den: float) -> str:
    if den <= 0:
        return "-"
    return f"{(100.0 * num / den):.1f}%"


def _score_run_with_ai(
    run_dir: Path,
    meta: dict[str, Any],
    steps: list[dict[str, Any]],
    engine: Any,
    *,
    force_rescore: bool,
) -> dict[int, dict[str, Any]]:
    cache_path = run_dir / "shadow_eval.jsonl"
    if cache_path.is_file() and not force_rescore:
        cached = _load_jsonl(cache_path)
        by_step = {int(r["step_id"]): r for r in cached if "step_id" in r}
        if by_step:
            return by_step

    game_id = f"style-{run_dir.name}"
    game_mode = meta.get("game_mode")
    eval_rows: list[dict[str, Any]] = []
    by_step: dict[int, dict[str, Any]] = {}

    for st in steps:
        if st.get("source") != "human":
            continue
        frame_rel = st.get("frame_file")
        if not frame_rel:
            continue
        frame_path = run_dir / str(frame_rel)
        if not frame_path.is_file():
            continue
        frame_bytes = frame_path.read_bytes()
        step_id = int(st.get("step_id", -1))
        prev_action = int(st.get("prev_action", -1))
        prev_step_id = st.get("prev_step_id")
        if prev_step_id is not None and int(prev_step_id) < 0:
            prev_step_id = None
        reset_flags = st.get("reset_flags")

        try:
            resp = engine.infer(
                req_id=max(1, step_id),
                game=game_id,
                frame_bytes=frame_bytes,
                prev_action=prev_action,
                prev_step_id=prev_step_id,
                reset_flags=int(reset_flags) if reset_flags is not None else None,
                peek=False,
                game_mode=str(game_mode) if game_mode else None,
            )
        except Exception as e:
            eval_rows.append({"step_id": step_id, "ok": False, "error": f"{type(e).__name__}: {e}"})
            continue

        if not resp.get("ok"):
            eval_rows.append({"step_id": step_id, "ok": False, "error": str(resp.get("error", "unknown"))})
            continue

        actions = resp.get("actions") or []
        chosen_row = int(st.get("chosen_row", -1))
        chosen_prob = None
        chosen_rank = None
        for idx, act in enumerate(actions):
            if int(act["row"]) == chosen_row:
                chosen_prob = float(act["prob"])
                chosen_rank = idx + 1
                break

        top1 = actions[0] if actions else {}
        cands = {int(c["row"]): c.get("label", "?") for c in (st.get("candidates") or [])}
        top1_row = int(top1.get("row", -1)) if top1 else -1

        row_eval = {
            "step_id": step_id,
            "ok": True,
            "model_file": resp.get("model_file"),
            "pwin": float(resp.get("pwin", 0.0)),
            "value": float(resp.get("value", 0.0)),
            "ai_top1_row": top1_row,
            "ai_top1_label": cands.get(top1_row, str(top1_row)),
            "ai_top1_prob": float(top1.get("prob", 0.0)) if top1 else 0.0,
            "ai_top2_rows": [int(a["row"]) for a in actions[:2]],
            "human_ai_prob": chosen_prob,
            "human_ai_rank": chosen_rank,
            "agrees_top1": (chosen_row >= 0 and top1_row == chosen_row),
            "agrees_top2": (chosen_row >= 0 and chosen_row in [int(a["row"]) for a in actions[:2]]),
        }
        eval_rows.append(row_eval)
        by_step[step_id] = row_eval

    if eval_rows:
        _write_jsonl(cache_path, eval_rows)
    return by_step


def analyze_runs(args: argparse.Namespace) -> int:
    runs_dir = Path(args.runs_dir)
    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)

    if not runs_dir.is_dir():
        msg = f"未找到录制目录: {runs_dir}\n请先在游戏中启用 SpireStyleRecorder 游玩至少一局。"
        out_path.write_text(f"# 个人打牌风格分析报告\n\n{msg}\n", encoding="utf-8")
        print(msg)
        return 0

    run_dirs = sorted(p for p in runs_dir.iterdir() if p.is_dir() and (p / "steps.jsonl").is_file())
    if not run_dirs:
        msg = f"在 {runs_dir} 下暂未找到任何有效对局（缺少 steps.jsonl）。"
        out_path.write_text(f"# 个人打牌风格分析报告\n\n{msg}\n", encoding="utf-8")
        print(msg)
        return 0

    engine = None
    ai_note = "已跳过（--no-ai）"
    if not args.no_ai:
        server_dir = Path(args.server_dir)
        models_dir = Path(args.models_dir)
        vocab_dir = Path(args.vocab_dir)
        if server_dir.is_dir() and models_dir.is_dir():
            sys.path.insert(0, str(server_dir))
            try:
                import infer  # type: ignore

                cands = infer.candidate_ckpts(models_dir, "auto")
                if cands:
                    char_ckpts = infer.discover_character_ckpts(models_dir)
                    engine = infer.AdvisorEngine(
                        cands[0],
                        device=args.device,
                        weights="ema",
                        vocab_dir=vocab_dir if vocab_dir.is_dir() else None,
                        char_ckpts=char_ckpts,
                        models_dir=models_dir,
                        allow_auto_switch=True,
                        selection_mode="auto",
                    )
                    ai_note = f"已启用（{len(char_ckpts)} 个角色模型，device={engine.model.device}）"
                else:
                    ai_note = f"未在 {models_dir} 找到 .pt 模型文件，已跳过 AI 对比"
            except Exception as e:
                ai_note = f"加载 AI 引擎失败（{type(e).__name__}: {e}），仅统计人类数据"
        else:
            ai_note = f"未找到 server/models 目录，仅统计人类数据"

    runs_summary: list[dict[str, Any]] = []
    kind_stats: dict[str, dict[str, float]] = collections.defaultdict(lambda: collections.Counter())
    card_offered: collections.Counter[str] = collections.Counter()
    card_picked: collections.Counter[str] = collections.Counter()
    card_ai_top1_picked: collections.Counter[str] = collections.Counter()
    card_reward_total = 0
    card_reward_skips = 0
    rest_heal_count = 0
    rest_smith_count = 0
    rest_other_count = 0
    rest_heal_hp_pcts: list[float] = []
    map_counts: collections.Counter[str] = collections.Counter()
    shop_gold_by_kind: collections.Counter[str] = collections.Counter()
    shop_buy_counts: collections.Counter[str] = collections.Counter()
    disagreements: list[dict[str, Any]] = []

    total_human_steps = 0
    total_matched_steps = 0
    total_ai_scored = 0
    total_ai_top1 = 0
    total_ai_top2 = 0
    human_ai_probs: list[float] = []

    for rdir in run_dirs:
        meta = _load_json(rdir / "meta.json")
        char = str(meta.get("character") or "UNKNOWN").upper()
        if args.character and char != args.character.strip().upper():
            continue
        steps = _load_jsonl(rdir / "steps.jsonl")
        if not steps:
            continue

        eval_by_step = (
            _score_run_with_ai(rdir, meta, steps, engine, force_rescore=args.force_rescore)
            if engine is not None
            else {}
        )

        human_steps_in_run = [s for s in steps if s.get("source") == "human"]
        matched_in_run = [s for s in human_steps_in_run if s.get("matched") and int(s.get("chosen_row", -1)) >= 0]

        runs_summary.append({
            "run_id": rdir.name,
            "character": char,
            "ascension": meta.get("ascension", "?"),
            "outcome": meta.get("outcome", "UNKNOWN"),
            "floor": meta.get("floor", "?"),
            "deck_size": len(meta.get("deck") or []),
            "human_steps": len(human_steps_in_run),
            "matched_steps": len(matched_in_run),
        })

        for st in human_steps_in_run:
            total_human_steps += 1
            if not st.get("matched") or int(st.get("chosen_row", -1)) < 0:
                continue
            total_matched_steps += 1

            kind = str(st.get("kind", "Unknown"))
            chosen_row = int(st["chosen_row"])
            think_ms = float(st.get("think_ms", 0))
            cands = st.get("candidates") or []
            ctx = st.get("context") or {}
            chosen_cand = next((c for c in cands if int(c.get("row", -1)) == chosen_row), None)
            step_id = int(st.get("step_id", -1))
            ev = eval_by_step.get(step_id)

            ks = kind_stats[kind]
            ks["count"] += 1
            ks["think_ms_sum"] += think_ms
            if len(cands) > 1:
                ks["multi_count"] += 1

            if ev and ev.get("ok") and len(cands) > 1:
                total_ai_scored += 1
                ks["ai_scored"] += 1
                if ev.get("agrees_top1"):
                    total_ai_top1 += 1
                    ks["ai_top1"] += 1
                if ev.get("agrees_top2"):
                    total_ai_top2 += 1
                    ks["ai_top2"] += 1
                hp_prob = ev.get("human_ai_prob")
                if hp_prob is not None:
                    human_ai_probs.append(float(hp_prob))
                    ks["ai_prob_sum"] += float(hp_prob)
                if not ev.get("agrees_top1"):
                    gap = float(ev.get("ai_top1_prob", 0.0)) - float(hp_prob or 0.0)
                    disagreements.append({
                        "run_id": rdir.name,
                        "character": char,
                        "floor": ctx.get("floor", "?"),
                        "kind": kind,
                        "human_label": st.get("chosen_label", "?"),
                        "human_prob": float(hp_prob or 0.0),
                        "human_rank": ev.get("human_ai_rank"),
                        "ai_label": ev.get("ai_top1_label", "?"),
                        "ai_prob": float(ev.get("ai_top1_prob", 0.0)),
                        "pwin": float(ev.get("pwin", 0.0)),
                        "gap": gap,
                    })

            if kind == "CardReward":
                card_reward_total += 1
                ai_top1_row = ev.get("ai_top1_row") if ev and ev.get("ok") else None
                for c in cands:
                    if c.get("verb") == "PickOfferCard" and c.get("card_id"):
                        cid = str(c["card_id"]) + ("+" if c.get("card_upgraded") else "")
                        card_offered[cid] += 1
                        if int(c.get("row", -1)) == chosen_row:
                            card_picked[cid] += 1
                        if ai_top1_row is not None and int(c.get("row", -1)) == int(ai_top1_row):
                            card_ai_top1_picked[cid] += 1
                if chosen_cand and chosen_cand.get("verb") != "PickOfferCard":
                    card_reward_skips += 1

            elif kind == "Rest" and chosen_cand:
                rid = chosen_cand.get("rest_id")
                if rid == "HEAL":
                    rest_heal_count += 1
                    hp = float(ctx.get("hp", 0))
                    mhp = float(ctx.get("max_hp", 0))
                    if mhp > 0:
                        rest_heal_hp_pcts.append(100.0 * hp / mhp)
                elif rid == "SMITH":
                    rest_smith_count += 1
                elif chosen_cand.get("verb") != "Proceed":
                    rest_other_count += 1

            elif kind == "Map" and chosen_cand and len(cands) > 1:
                mtype = str(chosen_cand.get("map_type") or "Unknown")
                map_counts[mtype] += 1

            elif kind == "Shop" and chosen_cand and chosen_cand.get("verb") == "ChooseOption":
                skind = str(chosen_cand.get("shop_kind") or "Other")
                price = int(chosen_cand.get("shop_price") or 0)
                shop_buy_counts[skind] += 1
                shop_gold_by_kind[skind] += price

    lines: list[str] = []
    lines.append("# 个人打牌风格画像与人机分歧报告\n")
    lines.append(f"- **统计目录**：`{runs_dir}`")
    lines.append(f"- **对局数量**：{len(runs_summary)} 局")
    lines.append(f"- **人类有效决策步数**：{total_matched_steps} / {total_human_steps}")
    lines.append(f"- **离线 AI 影子评分**：{ai_note}\n")

    lines.append("## 一、对局概览\n")
    lines.append("| 对局 ID | 角色 | 进阶 | 结局 | 到达层数 | 最终牌组张数 | 匹配步数 |")
    lines.append("|---|---|---|---|---|---|---|")
    for rs in runs_summary:
        lines.append(
            f"| `{rs['run_id']}` | {rs['character']} | A{rs['ascension']} | {rs['outcome']} | "
            f"{rs['floor']} | {rs['deck_size']} | {rs['matched_steps']}/{rs['human_steps']} |"
        )
    lines.append("")

    if total_ai_scored > 0:
        avg_prob = sum(human_ai_probs) / max(1, len(human_ai_probs))
        lines.append("## 二、人机决策一致率总览（仅统计多选一局面）\n")
        lines.append(f"- **总体 Top-1 一致率**：{_fmt_pct(total_ai_top1, total_ai_scored)} ({total_ai_top1}/{total_ai_scored})")
        lines.append(f"- **总体 Top-2 覆盖率**：{_fmt_pct(total_ai_top2, total_ai_scored)} ({total_ai_top2}/{total_ai_scored})")
        lines.append(f"- **AI 对你选择的平均概率赋值**：{100.0 * avg_prob:.1f}%\n")

    lines.append("## 三、各决策场景统计\n")
    lines.append("| 场景 | 步数 | 平均思考耗时 | AI Top-1 一致率 | AI Top-2 覆盖率 |")
    lines.append("|---|---|---|---|---|")
    for kind, ks in sorted(kind_stats.items(), key=lambda kv: -kv[1]["count"]):
        cnt = ks["count"]
        avg_ms = ks["think_ms_sum"] / max(1.0, cnt)
        t1 = _fmt_pct(ks["ai_top1"], ks["ai_scored"])
        t2 = _fmt_pct(ks["ai_top2"], ks["ai_scored"])
        lines.append(f"| {kind} | {int(cnt)} | {avg_ms:.0f} ms | {t1} | {t2} |")
    lines.append("")

    lines.append("## 四、宏观运营偏好\n")
    if card_reward_total > 0:
        lines.append(f"- **卡牌奖励跳过率**：{_fmt_pct(card_reward_skips, card_reward_total)} ({card_reward_skips}/{card_reward_total})")
    if rest_heal_count + rest_smith_count + rest_other_count > 0:
        total_rest = rest_heal_count + rest_smith_count + rest_other_count
        avg_rest_hp = (sum(rest_heal_hp_pcts) / len(rest_heal_hp_pcts)) if rest_heal_hp_pcts else 0.0
        lines.append(
            f"- **火堆选择**：锻造 {rest_smith_count} 次 ({_fmt_pct(rest_smith_count, total_rest)}) · "
            f"休息 {rest_heal_count} 次 ({_fmt_pct(rest_heal_count, total_rest)}，休息时平均血量 {avg_rest_hp:.1f}%)"
        )
    if map_counts:
        map_str = " / ".join(f"{k}: {v}" for k, v in map_counts.most_common())
        lines.append(f"- **多分支路线选择分布**：{map_str}")
    if shop_buy_counts:
        shop_str = " / ".join(f"{k}: {v}次({shop_gold_by_kind[k]}金)" for k, v in shop_buy_counts.most_common())
        lines.append(f"- **商店消费分布**：{shop_str}")
    lines.append("")

    if card_offered:
        lines.append("## 五、抓牌偏好榜（出现次数 >= 2）\n")
        lines.append("| 卡牌 | 出现次数 | 你的抓牌率 | AI Top-1 抓牌率 | 偏好差(人-AI) |")
        lines.append("|---|---|---|---|---|")
        rows_c = []
        for cid, off in card_offered.items():
            if off < 2 and len(card_offered) > 15:
                continue
            hp = card_picked[cid] / off
            ap = card_ai_top1_picked[cid] / off
            rows_c.append((cid, off, hp, ap, hp - ap))
        rows_c.sort(key=lambda x: (-x[2], -x[1]))
        for cid, off, hp, ap, diff in rows_c[:30]:
            ai_col = f"{100.0 * ap:.1f}%" if total_ai_scored > 0 else "-"
            diff_col = f"{100.0 * diff:+.1f}%" if total_ai_scored > 0 else "-"
            lines.append(f"| `{cid}` | {off} | {100.0 * hp:.1f}% | {ai_col} | {diff_col} |")
        lines.append("")

    if disagreements:
        lines.append("## 六、人机分歧最大的 Top-25 决策（便于复盘）\n")
        lines.append("| 对局 | 层数 | 场景 | 你的选择 (AI打分/排名) | AI 首选 (概率) | 当前胜率估算 |")
        lines.append("|---|---|---|---|---|---|")
        disagreements.sort(key=lambda x: -x["gap"])
        for d in disagreements[:25]:
            rk = f"#{d['human_rank']}" if d["human_rank"] else "未入列"
            lines.append(
                f"| `{d['run_id']}` | F{d['floor']} | {d['kind']} | "
                f"{d['human_label']} ({100.0 * d['human_prob']:.1f}%, {rk}) | "
                f"{d['ai_label']} ({100.0 * d['ai_prob']:.1f}%) | {100.0 * d['pwin']:.1f}% |"
            )
        lines.append("")

    report_text = "\n".join(lines)
    out_path.write_text(report_text, encoding="utf-8")
    print(f"Style report written -> {out_path}")
    print(f"Runs: {len(runs_summary)}, Human matched steps: {total_matched_steps}/{total_human_steps}, AI scored: {total_ai_scored}")
    if total_ai_scored > 0:
        print(f"Top-1 agreement: {_fmt_pct(total_ai_top1, total_ai_scored)}, Top-2: {_fmt_pct(total_ai_top2, total_ai_scored)}")
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Analyze SpireStyleRecorder runs and score against SpireNet")
    ap.add_argument("--runs-dir", default=str(_default_runs_dir()), help="Directory containing recorded run folders")
    ap.add_argument("--models-dir", default=str(_default_models_dir()), help="Directory containing SpireNet .pt weights")
    ap.add_argument("--vocab-dir", default=str(Path(__file__).resolve().parents[2] / "spire-advisor" / "vocab"), help="Vocab directory")
    ap.add_argument("--server-dir", default=str(Path(__file__).resolve().parents[2] / "spire-advisor" / "server"), help="SpireAdvisor server directory")
    ap.add_argument("--out", default=str(_default_out_path()), help="Output Markdown report path")
    ap.add_argument("--character", default="", help="Optional character filter (e.g. SILENT)")
    ap.add_argument("--no-ai", action="store_true", help="Skip offline AI shadow scoring")
    ap.add_argument("--force-rescore", action="store_true", help="Ignore cached shadow_eval.jsonl")
    ap.add_argument("--device", default="cpu", help="cpu|cuda|auto")
    args = ap.parse_args(argv)
    return analyze_runs(args)


if __name__ == "__main__":
    raise SystemExit(main())
