"""KL-regularized Behavioral Cloning (BC) fine-tuner for SpireNet checkpoints.

Loads a base SpireNet `*-ema.pt` checkpoint and replays human gameplay runs
recorded by SpireStyleRecorder (`steps.jsonl` + `frames/*.bin`), updating the
policy with:

    L = w_kind * CrossEntropy(pi_theta(a|s), a_human) + kl_beta * KL(pi_base(.|s) || pi_theta(.|s))

Exports a clean `weights_only=True`-compatible `.pt` checkpoint that can be
dropped into `%LOCALAPPDATA%/SpireAdvisor/models/` and loaded directly by the
official SpireAdvisor mod.
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
from pathlib import Path
from typing import Any

import numpy as np
import torch
import torch.nn.functional as F

MACRO_KINDS = frozenset({
    "Map",
    "CardReward",
    "CardSelect",
    "Shop",
    "Rest",
    "Event",
    "Reward",
    "Treasure",
    "Bundle",
    "Confirm",
})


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


def _resolve_base_ckpt(args: argparse.Namespace, infer_mod: Any) -> tuple[Path, str]:
    if args.base_ckpt:
        ckpt = Path(args.base_ckpt)
        if not ckpt.is_file():
            raise FileNotFoundError(f"base checkpoint not found: {ckpt}")
        ch = (args.character or "").strip().upper()
        if not ch:
            ch = str(infer_mod.infer_character_from_ckpt_name(ckpt) or "").upper()
        if not ch:
            raise ValueError("could not infer --character from --base-ckpt; pass --character explicitly")
        return ckpt, ch

    ch = (args.character or "").strip().upper()
    if not ch:
        raise ValueError("pass either --character (e.g. SILENT) or --base-ckpt <path>")
    models_dir = Path(args.models_dir)
    char_map = infer_mod.discover_character_ckpts(models_dir)
    if ch in char_map:
        return char_map[ch], ch
    cands = infer_mod.candidate_ckpts(models_dir, ch.lower())
    if cands:
        return cands[0], ch
    raise FileNotFoundError(f"no base checkpoint found for character {ch!r} in {models_dir}")


def _collect_training_samples(
    runs_dir: Path,
    character: str,
    loaded: Any,
    infer_mod: Any,
    proto_mod: Any,
    *,
    only_wins: bool,
    include_non_human: bool,
    macro_weight: float,
    combat_weight: float,
) -> list[dict[str, Any]]:
    if not runs_dir.is_dir():
        raise FileNotFoundError(f"runs directory not found: {runs_dir}")

    items: list[dict[str, Any]] = []
    skipped_mismatch = 0
    skipped_banned = 0
    used_runs = 0

    for rdir in sorted(p for p in runs_dir.iterdir() if p.is_dir() and (p / "steps.jsonl").is_file()):
        meta = _load_json(rdir / "meta.json")
        run_char = str(meta.get("character") or "").upper()
        if run_char != character:
            continue
        if only_wins and str(meta.get("outcome") or "").upper() != "VICTORY":
            continue

        steps = _load_jsonl(rdir / "steps.jsonl")
        if not steps:
            continue

        trackers = loaded.make_trackers()
        hist = trackers.history
        cyc = trackers.cycle
        run_added = 0
        last_attempt = None

        for st in steps:
            src = str(st.get("source") or "")
            if not include_non_human and src != "human":
                continue
            if not st.get("matched"):
                continue

            attempt = st.get("attempt", 1)
            if last_attempt is not None and attempt != last_attempt:
                if hist is not None:
                    hist.clear()
                if cyc is not None:
                    cyc.clear()
            last_attempt = attempt

            frame_rel = st.get("frame_file")
            if not frame_rel:
                continue
            frame_path = rdir / str(frame_rel)
            if not frame_path.is_file():
                continue

            frame = proto_mod.parse_frame(frame_path.read_bytes())
            if not frame.is_obs or frame.elided or frame.n_actions <= 0:
                continue
            if frame.vocab_hash not in loaded.accepted_vocab_hashes:
                skipped_mismatch += 1
                continue
            if int(frame.header[8]) not in loaded.allowed_n_tables:
                skipped_mismatch += 1
                continue

            chosen_row = int(st.get("chosen_row", -1))
            if chosen_row < 0 or chosen_row >= int(frame.n_actions):
                continue

            enc = loaded.tok.encode_batch([frame], sort=True)
            if hist is not None:
                obs_h = hist.observe(frame)
                enc.history[0] = obs_h
            sample = enc.samples()[0]
            if hist is not None and sample.history is not None:
                sample.history[:] = enc.history[0]

            active_bans: tuple[int, ...] = ()
            if cyc is not None:
                cyc.observe(frame, sample)
                active_bans = cyc.active_bans

            if int(frame.n_actions) > 1 and chosen_row not in active_bans:
                kind = str(st.get("kind") or "")
                w = float(macro_weight if kind in MACRO_KINDS else combat_weight)
                items.append({
                    "sample": sample,
                    "n_actions": int(frame.n_actions),
                    "target": chosen_row,
                    "weight": w,
                    "kind": kind,
                })
                run_added += 1
            elif chosen_row in active_bans:
                skipped_banned += 1

            if hist is not None:
                hist.record(frame, sample, chosen_row)
            if cyc is not None and chosen_row not in active_bans:
                cyc.record(frame, chosen_row)

        if run_added > 0:
            used_runs += 1

    print(
        f"Collected {len(items)} training steps from {used_runs} {character} run(s) "
        f"(skipped_mismatch={skipped_mismatch}, skipped_banned={skipped_banned})"
    )
    return items


def _eval_accuracy(
    net: Any,
    tok: Any,
    items: list[dict[str, Any]],
    device: torch.device,
    batch_size: int,
    batch_to_fn: Any,
) -> tuple[float, int]:
    correct = 0
    total = 0
    with torch.inference_mode():
        for lo in range(0, len(items), batch_size):
            chunk = items[lo : lo + batch_size]
            batch = tok.collate([x["sample"] for x in chunk])
            out = net(batch_to_fn(batch, device, non_blocking=False))
            logits = out["logits"].detach().float().cpu()
            for j, item in enumerate(chunk):
                na = item["n_actions"]
                lg = logits[j, :na]
                finite = torch.isfinite(lg)
                if not bool(finite.any()):
                    continue
                pred = int(torch.argmax(torch.where(finite, lg, torch.tensor(-1e9))))
                if pred == item["target"]:
                    correct += 1
                total += 1
    return (correct / max(1, total)), total


def run_finetune(args: argparse.Namespace) -> int:
    server_dir = Path(args.server_dir)
    if not server_dir.is_dir():
        raise FileNotFoundError(f"server dir not found: {server_dir}")
    sys.path.insert(0, str(server_dir))

    import infer  # type: ignore
    from spire import proto as proto_mod  # type: ignore
    from spire.tokenize import batch_to  # type: ignore

    ckpt_path, character = _resolve_base_ckpt(args, infer)
    device = infer.resolve_device(args.device)
    vocab_dir = Path(args.vocab_dir) if args.vocab_dir else None

    print(f"Loading base checkpoint: {ckpt_path} (character={character}, device={device})")
    loaded = infer.load_model(
        ckpt_path,
        device=device,
        weights="ema",
        rules_mode="ckpt",
        vocab_dir=vocab_dir,
    )

    items = _collect_training_samples(
        Path(args.runs_dir),
        character,
        loaded,
        infer,
        proto_mod,
        only_wins=args.only_wins,
        include_non_human=args.include_non_human,
        macro_weight=args.macro_weight,
        combat_weight=args.combat_weight,
    )
    if not items:
        raise RuntimeError(
            f"no valid training steps found for {character} in {args.runs_dir} "
            "(play at least one run with SpireStyleRecorder first)"
        )

    net = loaded.net
    tok = loaded.tok
    bs = max(1, int(args.batch_size))

    # Precompute frozen base-policy logits for KL regularization
    base_logits_list: list[torch.Tensor] = []
    with torch.inference_mode():
        for lo in range(0, len(items), bs):
            chunk = items[lo : lo + bs]
            batch = tok.collate([x["sample"] for x in chunk])
            out = net(batch_to(batch, device, non_blocking=False))
            lg = out["logits"].detach().float().cpu()
            for j, item in enumerate(chunk):
                base_logits_list.append(lg[j, : item["n_actions"]].clone())

    acc_before, total_eval = _eval_accuracy(net, tok, items, device, bs, batch_to)
    print(f"Pre-finetune human top-1 match: {100.0 * acc_before:.2f}% ({total_eval} steps)")

    net.eval()
    net.requires_grad_(True)
    optimizer = torch.optim.AdamW([p for p in net.parameters() if p.requires_grad], lr=args.lr, weight_decay=1e-4)

    rng = np.random.default_rng(42)
    for epoch in range(1, args.epochs + 1):
        perm = rng.permutation(len(items))
        loss_sum = 0.0
        ce_sum = 0.0
        kl_sum = 0.0
        used_batches = 0

        for lo in range(0, len(items), bs):
            idxs = perm[lo : lo + bs]
            chunk = [items[int(i)] for i in idxs]
            base_chunk = [base_logits_list[int(i)] for i in idxs]
            batch = tok.collate([x["sample"] for x in chunk])

            optimizer.zero_grad(set_to_none=True)
            out = net(batch_to(batch, device, non_blocking=False))
            logits_all = out["logits"].float()

            per_sample_losses: list[torch.Tensor] = []
            per_ce: list[float] = []
            per_kl: list[float] = []

            for j, item in enumerate(chunk):
                na = item["n_actions"]
                target = item["target"]
                lg = logits_all[j, :na]
                base_lg = base_chunk[j].to(device)
                legal = torch.isfinite(lg) & torch.isfinite(base_lg)
                if not bool(legal[target].item()):
                    continue

                lg_legal = lg[legal]
                base_legal = base_lg[legal]
                target_pos = int(legal[:target].sum().item())

                log_p = F.log_softmax(lg_legal, dim=-1)
                ce_i = -log_p[target_pos]
                base_p = F.softmax(base_legal, dim=-1)
                kl_i = torch.sum(base_p * (F.log_softmax(base_legal, dim=-1) - log_p))

                loss_i = item["weight"] * ce_i + args.kl_beta * kl_i
                per_sample_losses.append(loss_i)
                per_ce.append(float(ce_i.detach().cpu()))
                per_kl.append(float(kl_i.detach().cpu()))

            if not per_sample_losses:
                continue

            loss = torch.stack(per_sample_losses).mean()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), max_norm=args.max_grad_norm)
            optimizer.step()

            loss_sum += float(loss.detach().cpu())
            ce_sum += float(np.mean(per_ce))
            kl_sum += float(np.mean(per_kl))
            used_batches += 1

        denom = max(1, used_batches)
        print(
            f"Epoch {epoch}/{args.epochs} | loss={loss_sum / denom:.4f} "
            f"ce={ce_sum / denom:.4f} kl={kl_sum / denom:.4f}"
        )

    net.eval()
    net.requires_grad_(False)
    acc_after, _ = _eval_accuracy(net, tok, items, device, bs, batch_to)
    print(f"Post-finetune human top-1 match: {100.0 * acc_after:.2f}% ({total_eval} steps)")

    raw_ck = dict(torch.load(ckpt_path, map_location="cpu", weights_only=True))
    old_ema = raw_ck.get("ema") or {}
    new_state = {}
    for k, v in net.state_dict().items():
        ref_t = old_ema.get(k)
        target_dtype = ref_t.dtype if isinstance(ref_t, torch.Tensor) else v.dtype
        new_state[k] = v.detach().cpu().to(dtype=target_dtype).contiguous()

    raw_ck["ema"] = new_state
    if "model" in raw_ck and isinstance(raw_ck["model"], dict):
        raw_ck["model"] = {k: t.clone() for k, t in new_state.items()}

    counters = dict(raw_ck.get("counters") or {})
    counters["version"] = int(counters.get("version", 0)) + 1
    raw_ck["counters"] = counters

    extra = dict(raw_ck.get("extra") or {})
    extra["style_finetuned"] = True
    raw_ck["extra"] = extra

    out_path = Path(args.out) if args.out else (Path(__file__).resolve().parents[1] / "out" / f"MY_{character}-style.pt")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    torch.save(raw_ck, out_path)
    print(f"Saved fine-tuned checkpoint -> {out_path}")

    if args.install_to_advisor:
        advisor_models = Path(args.models_dir)
        advisor_models.mkdir(parents=True, exist_ok=True)
        dest = advisor_models / out_path.name
        shutil.copy2(out_path, dest)
        print(f"Installed into SpireAdvisor models -> {dest}")

    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="KL-BC fine-tuning for SpireNet from SpireStyleRecorder runs")
    ap.add_argument("--runs-dir", default=str(_default_runs_dir()), help="Directory containing recorded run folders")
    ap.add_argument("--base-ckpt", default="", help="Optional explicit path to base *-ema.pt checkpoint")
    ap.add_argument("--models-dir", default=str(_default_models_dir()), help="Directory containing SpireNet .pt weights")
    ap.add_argument("--vocab-dir", default=str(Path(__file__).resolve().parents[2] / "spire-advisor" / "vocab"), help="Vocab directory")
    ap.add_argument("--server-dir", default=str(Path(__file__).resolve().parents[2] / "spire-advisor" / "server"), help="SpireAdvisor server directory")
    ap.add_argument("--character", default="", help="Target character (SILENT/IRONCLAD/DEFECT/REGENT/NECROBINDER/FOOL)")
    ap.add_argument("--out", default="", help="Output .pt path (default: out/MY_<CHAR>-style.pt)")
    ap.add_argument("--install-to-advisor", action="store_true", help="Copy exported .pt into SpireAdvisor models folder")
    ap.add_argument("--only-wins", action="store_true", help="Only train on VICTORY runs")
    ap.add_argument("--include-non-human", action="store_true", help="Include auto_single steps (default: human only)")
    ap.add_argument("--macro-weight", type=float, default=2.0, help="Loss weight on macro choices (default: 2.0)")
    ap.add_argument("--combat-weight", type=float, default=1.0, help="Loss weight on combat actions (default: 1.0)")
    ap.add_argument("--kl-beta", type=float, default=0.5, help="KL regularization strength toward base policy (default: 0.5)")
    ap.add_argument("--lr", type=float, default=5e-5, help="AdamW learning rate (default: 5e-5)")
    ap.add_argument("--epochs", type=int, default=3, help="Training epochs (default: 3)")
    ap.add_argument("--batch-size", type=int, default=16, help="Mini-batch size (default: 16)")
    ap.add_argument("--max-grad-norm", type=float, default=1.0, help="Gradient clipping norm (default: 1.0)")
    ap.add_argument("--device", default="auto", help="auto|cuda|cpu")
    args = ap.parse_args(argv)
    return run_finetune(args)


if __name__ == "__main__":
    raise SystemExit(main())
