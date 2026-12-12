"""End-to-end automated verification for analyze_style.py & finetune_style.py.

Synthesizes a realistic Calc6r4 (reset_flags=134216475) recorded SILENT run,
runs offline style analysis + AI shadow scoring against the real installed
SILENT-s59r4-h18-v244774-ema.pt checkpoint, runs 1-epoch KL-BC fine-tuning,
and verifies the exported .pt loads and infers cleanly inside SpireAdvisor's
installed server engine.
"""
from __future__ import annotations

import json
import math
import os
import sys
import tempfile
from pathlib import Path

WORKSPACE_ROOT = Path(__file__).resolve().parents[2]
ADVISOR_SERVER = WORKSPACE_ROOT / "spire-advisor" / "server"
ADVISOR_TESTS = ADVISOR_SERVER / "tests"
VOCAB_DIR = WORKSPACE_ROOT / "spire-advisor" / "vocab"
INSTALLED_SERVER = Path(r"D:\steam\steamapps\common\Slay the Spire 2\mods\SpireAdvisor\server")
INSTALLED_VOCAB = Path(r"D:\steam\steamapps\common\Slay the Spire 2\mods\SpireAdvisor\vocab")
INSTALLED_MODELS = Path(os.environ.get("LOCALAPPDATA", "")) / "SpireAdvisor" / "models"

sys.path.insert(0, str(ADVISOR_SERVER))
sys.path.insert(0, str(ADVISOR_TESTS))
sys.path.insert(0, str(Path(__file__).resolve().parent))

import analyze_style  # type: ignore
import finetune_style  # type: ignore
from spire import schema as S  # type: ignore
from spire.vocab import Catalog, Vocab  # type: ignore
import test_server  # type: ignore


def _build_synthetic_run(runs_dir: Path, vocab_dir: Path) -> Path:
    vocab = Vocab.load(vocab_dir / "vocab.json")
    catalog = Catalog.load(vocab_dir / "catalog.json", vocab)

    silent_cid = vocab.id("character", "SILENT")
    strike_id = vocab.id("card", "STRIKE_SILENT")
    defend_id = vocab.id("card", "DEFEND_SILENT")
    neutralize_id = vocab.id("card", "NEUTRALIZE")
    survivor_id = vocab.id("card", "SURVIVOR")

    run_dir = runs_dir / "20261211_180000_SILENT_A10_1"
    frames_dir = run_dir / "frames"
    frames_dir.mkdir(parents=True, exist_ok=True)

    meta = {
        "run_id": run_dir.name,
        "recorder_version": "1.0.0",
        "game_version": "v0.115.0",
        "vocab_hash": f"0x{vocab.hash & 0xFFFFFFFF:08X}",
        "reset_flags": 134216475,
        "character": "SILENT",
        "ascension": 10,
        "game_mode": "Standard",
        "outcome": "VICTORY",
        "act": 1,
        "floor": 6,
        "deck": [
            {"id": "STRIKE_SILENT", "upgraded": False},
            {"id": "DEFEND_SILENT", "upgraded": False},
            {"id": "NEUTRALIZE", "upgraded": True},
        ],
        "relics": ["RING_OF_THE_SNAKE"],
        "potions": [],
        "human_steps": 5,
        "unmatched_steps": 0,
    }
    (run_dir / "meta.json").write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")

    c6_flags = dict(
        vocab_hash=vocab.hash,
        catalog_hash=catalog.hash,
        episode_id=1,
        seats=[(0, silent_cid, 5)],
        include_forecast=True,
        include_calc=True,
        include_struct_ref=True,
        include_public_v2=True,
        include_calc5=True,
        include_calc6=True,
    )

    # 1. Combat
    f1 = test_server._pack_obs_frame(
        **c6_flags,
        step_id=1,
        kind=int(S.Kind.COMBAT),
        in_combat=True,
        floor=1,
        map_nodes=1,
        actions=[
            (int(S.Verb.PLAY_CARD), 0),
            (int(S.Verb.PLAY_CARD), 1),
            (int(S.Verb.END_TURN), 0),
        ],
        cards=[
            (int(S.Zone.HAND), 0, 1, neutralize_id, 0),
            (int(S.Zone.HAND), 1, 1, strike_id, 0),
            (int(S.Zone.DRAW), 0, 1, defend_id, 0),
        ],
    )
    # 2. CardReward
    f2 = test_server._pack_obs_frame(
        **c6_flags,
        step_id=2,
        kind=int(S.Kind.CARD_REWARD),
        in_combat=False,
        floor=1,
        actions=[
            (int(S.Verb.PICK_OFFER_CARD), 0),
            (int(S.Verb.PICK_OFFER_CARD), 1),
            (int(S.Verb.PICK_OFFER_CARD), 2),
            (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
        ],
        cards=[
            (int(S.Zone.OFFER), 0, 1, neutralize_id, 0),
            (int(S.Zone.OFFER), 1, 1, survivor_id, 0),
            (int(S.Zone.OFFER), 2, 1, defend_id, 0),
        ],
        options=[(int(S.OptionKind.CARD_REWARD_ALT), 0, 0)],
    )
    # 3. Rest
    f3 = test_server._pack_obs_frame(
        **c6_flags,
        step_id=3,
        kind=int(S.Kind.REST),
        in_combat=False,
        floor=2,
        actions=[
            (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
            (int(S.Verb.CHOOSE_OPTION), 1, int(S.Table.OPTIONS)),
        ],
        options=[
            (int(S.OptionKind.REST_OPTION), 0, 0),
            (int(S.OptionKind.REST_OPTION), 1, 1),
        ],
    )
    # 4. Map
    f4 = test_server._pack_obs_frame(
        **c6_flags,
        step_id=4,
        kind=int(S.Kind.MAP),
        in_combat=False,
        floor=2,
        map_nodes=2,
        actions=[
            (int(S.Verb.TRAVEL), 0, int(S.Table.MAP_NODES)),
            (int(S.Verb.TRAVEL), 1, int(S.Table.MAP_NODES)),
        ],
    )
    # 5. Shop
    f5 = test_server._pack_obs_frame(
        **c6_flags,
        step_id=5,
        kind=int(S.Kind.SHOP),
        in_combat=False,
        floor=3,
        seat_gold=150,
        actions=[
            (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
            (int(S.Verb.PROCEED), 0),
        ],
        options=[
            (int(S.OptionKind.SHOP_ENTRY), 0, 75),
        ],
    )

    step_specs = [
        (1, "Combat", f1, -1, -1, 0, "打出 中和", [
            {"row": 0, "verb": "PlayCard", "label": "打出 中和", "card_id": "NEUTRALIZE", "card_upgraded": False},
            {"row": 1, "verb": "PlayCard", "label": "打出 打击", "card_id": "STRIKE_SILENT", "card_upgraded": False},
            {"row": 2, "verb": "EndTurn", "label": "结束回合"},
        ]),
        (2, "CardReward", f2, 0, 1, 1, "选牌 生存者", [
            {"row": 0, "verb": "PickOfferCard", "label": "选牌 中和", "card_id": "NEUTRALIZE", "card_upgraded": False},
            {"row": 1, "verb": "PickOfferCard", "label": "选牌 生存者", "card_id": "SURVIVOR", "card_upgraded": False},
            {"row": 2, "verb": "PickOfferCard", "label": "选牌 防御", "card_id": "DEFEND_SILENT", "card_upgraded": False},
            {"row": 3, "verb": "ChooseOption", "label": "跳过卡牌奖励", "alt_id": "Skip"},
        ]),
        (3, "Rest", f3, 1, 2, 1, "锻造 (升级)", [
            {"row": 0, "verb": "ChooseOption", "label": "休息", "rest_id": "HEAL"},
            {"row": 1, "verb": "ChooseOption", "label": "锻造 (升级)", "rest_id": "SMITH"},
        ]),
        (4, "Map", f4, 1, 3, 0, "路线 左 · 精英", [
            {"row": 0, "verb": "Travel", "label": "路线 左 · 精英", "map_type": "Elite"},
            {"row": 1, "verb": "Travel", "label": "路线 右 · 普通怪", "map_type": "Monster"},
        ]),
        (5, "Shop", f5, 0, 4, 0, "购买 移除卡牌服务 (75金)", [
            {"row": 0, "verb": "ChooseOption", "label": "购买 移除卡牌服务 (75金)", "shop_kind": "Removal", "shop_price": 75},
            {"row": 1, "verb": "Proceed", "label": "离开商店"},
        ]),
    ]

    steps_lines = []
    for sid, kind, fbytes, pa, ps, chosen_row, chosen_label, cands in step_specs:
        rel = f"frames/{sid:05d}.bin"
        (run_dir / rel).write_bytes(fbytes)
        steps_lines.append(json.dumps({
            "step_id": sid,
            "attempt": 1,
            "episode": 1,
            "think_ms": 1200,
            "source": "human",
            "kind": kind,
            "reset_flags": 134216475,
            "prev_action": pa,
            "prev_step_id": ps,
            "matched": True,
            "chosen_row": chosen_row,
            "chosen_label": chosen_label,
            "frame_file": rel,
            "context": {"character": "SILENT", "floor": sid, "hp": 55, "max_hp": 70, "gold": 150},
            "candidates": cands,
        }, ensure_ascii=False))

    (run_dir / "steps.jsonl").write_text("\n".join(steps_lines) + "\n", encoding="utf-8")
    return run_dir


def main() -> int:
    assert INSTALLED_MODELS.is_dir(), f"missing installed models dir: {INSTALLED_MODELS}"
    server_dir = INSTALLED_SERVER if INSTALLED_SERVER.is_dir() else ADVISOR_SERVER
    vocab_dir = INSTALLED_VOCAB if INSTALLED_VOCAB.is_dir() else VOCAB_DIR

    with tempfile.TemporaryDirectory(prefix="spire_style_test_") as tmp:
        tmp_path = Path(tmp)
        runs_dir = tmp_path / "runs"
        run_dir = _build_synthetic_run(runs_dir, vocab_dir)
        report_path = tmp_path / "style_report.md"

        rc = analyze_style.main([
            "--runs-dir", str(runs_dir),
            "--models-dir", str(INSTALLED_MODELS),
            "--vocab-dir", str(vocab_dir),
            "--server-dir", str(server_dir),
            "--out", str(report_path),
            "--device", "cpu",
        ])
        assert rc == 0, f"analyze_style failed with {rc}"
        shadow_path = run_dir / "shadow_eval.jsonl"
        assert shadow_path.is_file(), "shadow_eval.jsonl missing"
        shadow_rows = [json.loads(line) for line in shadow_path.read_text(encoding="utf-8").splitlines() if line.strip()]
        assert len(shadow_rows) == 5 and all(r.get("ok") is True for r in shadow_rows), shadow_rows
        report_text = report_path.read_text(encoding="utf-8")
        assert "人机决策一致率总览" in report_text, "missing agreement section"
        assert "抓牌偏好榜" in report_text, "missing card preference section"
        print("Check 1 OK: analyze_style.py produced shadow_eval.jsonl and style_report.md")

        exported_ckpt = tmp_path / "MY_SILENT-test.pt"
        rc2 = finetune_style.main([
            "--runs-dir", str(runs_dir),
            "--models-dir", str(INSTALLED_MODELS),
            "--vocab-dir", str(vocab_dir),
            "--server-dir", str(server_dir),
            "--character", "SILENT",
            "--epochs", "1",
            "--batch-size", "4",
            "--device", "cpu",
            "--out", str(exported_ckpt),
        ])
        assert rc2 == 0, f"finetune_style failed with {rc2}"
        assert exported_ckpt.is_file(), "exported checkpoint missing"
        print("Check 2 OK: finetune_style.py exported", exported_ckpt.name)

        # Verify exported checkpoint loads and runs inference in SpireAdvisor's installed server
        if str(server_dir) not in sys.path:
            sys.path.insert(0, str(server_dir))
        import infer  # type: ignore

        engine = infer.AdvisorEngine(
            exported_ckpt,
            device="cpu",
            weights="ema",
            vocab_dir=vocab_dir,
        )
        frame1 = (run_dir / "frames" / "00001.bin").read_bytes()
        resp = engine.infer(
            req_id=1,
            game="verify-style",
            frame_bytes=frame1,
            reset_flags=134216475,
        )
        assert resp.get("ok") is True, resp
        assert math.isfinite(float(resp["pwin"])), resp
        assert len(resp["actions"]) == 3, resp
        print("Check 3 OK: exported MY_SILENT-test.pt loaded and inferred cleanly in SpireAdvisor AdvisorEngine!")

    print("ALL STYLE RECORDER TOOL CHECKS PASSED!")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
