#!/usr/bin/env python3
"""Zero-dependency CLI for inspecting, previewing, saving, and seeding WLED presets."""

from __future__ import annotations

import argparse
import json
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

DEFAULT_FALLBACK_IP = "192.168.1.94"
REPO_ROOT = Path(__file__).resolve().parents[2]
APPSETTINGS_PATH = REPO_ROOT / "appsettings.json"
MAX_PRESET_SLOT = 250
MAX_PRESET_NAME_BYTES = 32


def build_starter_presets() -> list[tuple[str, dict[str, Any]]]:
    """Starter Evening and Christmas presets matching KitchenCabinetWled.cs."""
    def make_payload(
        fx: int,
        pal: int,
        sx: int,
        ix: int,
        bri: int = 255,
        col: list[list[int]] | None = None,
        c1: int = 128,
        c2: int = 128,
        c3: int = 16,
        o1: bool = False,
    ) -> dict[str, Any]:
        seg: dict[str, Any] = {
            "id": 0,
            "fx": fx,
            "pal": pal,
            "sx": sx,
            "ix": ix,
            "c1": c1,
            "c2": c2,
            "c3": c3,
            "o1": o1,
            "o2": False,
            "o3": False,
        }
        if col:
            seg["col"] = col
        return {"on": True, "bri": bri, "seg": [seg]}

    return [
        # Evening presets
        ("Evening - Amber Candlelight", make_payload(102, 0, 75, 175, col=[[255, 138, 28], [40, 12, 0]])),
        ("Evening - Warm Hearth Drift", make_payload(67, 4, 32, 110, col=[[255, 168, 76], [230, 82, 12], [110, 22, 4]])),
        ("Evening - Copper Ember", make_payload(107, 47, 36, 96)),
        ("Evening - Champagne Twinkle", make_payload(80, 4, 38, 140, col=[[255, 200, 125], [220, 115, 28], [36, 12, 2]], o1=False)),
        ("Evening - Golden Hour Flow", make_payload(110, 13, 28, 80)),
        ("Evening - Velvet Sunset", make_payload(115, 21, 24, 72)),
        ("Evening - Rose Glow", make_payload(67, 4, 26, 95, col=[[255, 182, 120], [225, 72, 68], [96, 20, 48]])),
        ("Evening - Moonlit Pacifica", make_payload(101, 51, 42, 120)),
        # Christmas presets
        ("Christmas - Vintage C9 Twinkle", make_payload(80, 48, 42, 150, o1=False)),
        ("Christmas - Holly & Gold Drift", make_payload(67, 4, 30, 105, col=[[220, 18, 18], [16, 130, 32], [255, 190, 75]])),
        ("Christmas - Crimson Candle", make_payload(102, 0, 70, 175, col=[[235, 36, 16], [52, 8, 2]])),
        ("Christmas - Evergreen Fairy", make_payload(103, 0, 48, 90, col=[[12, 92, 26], [0, 0, 0], [255, 224, 155]])),
        ("Christmas - Peppermint Flow", make_payload(110, 4, 28, 85, col=[[235, 16, 20], [255, 232, 210], [180, 12, 18]])),
        ("Christmas - C9 Holiday Shimmer", make_payload(74, 52, 48, 135)),
        ("Christmas - Winter Pine Glow", make_payload(107, 10, 32, 96)),
        ("Christmas - Velvet Noel", make_payload(115, 5, 24, 78, col=[[210, 18, 28], [255, 198, 95], [14, 118, 34]])),
    ]


def load_default_ip() -> str:
    if APPSETTINGS_PATH.is_file():
        try:
            data = json.loads(APPSETTINGS_PATH.read_text(encoding="utf-8"))
            ip = data.get("Wled", {}).get("KitchenCabinetsIp")
            if isinstance(ip, str) and ip.strip():
                return ip.strip()
        except (OSError, json.JSONDecodeError):
            pass
    return DEFAULT_FALLBACK_IP


class WledClient:
    def __init__(self, ip: str, timeout: float = 8.0) -> None:
        self.ip = ip
        self.base_url = f"http://{ip}"
        self.timeout = timeout

    def get_json(self, path: str) -> Any:
        url = f"{self.base_url}{path}"
        req = urllib.request.Request(url, method="GET")
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as resp:
                raw = resp.read().decode("utf-8")
                return json.loads(raw) if raw else {}
        except urllib.error.URLError as exc:
            raise RuntimeError(f"GET {url} failed: {exc}") from exc

    def post_state(self, payload: dict[str, Any]) -> Any:
        url = f"{self.base_url}/json/state"
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=body,
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as resp:
                raw = resp.read().decode("utf-8")
                return json.loads(raw) if raw else {}
        except urllib.error.URLError as exc:
            raise RuntimeError(f"POST {url} failed: {exc}") from exc


def find_lowest_free_slot(presets: dict[str, Any]) -> int:
    used: set[int] = set()
    for key in presets:
        if key.isdigit():
            slot = int(key)
            if slot > 0 and presets[key]:
                used.add(slot)
    for slot in range(1, MAX_PRESET_SLOT + 1):
        if slot not in used:
            return slot
    raise RuntimeError(f"No free preset slots available in 1..{MAX_PRESET_SLOT}")


def parse_colors(raw: str) -> list[list[int]]:
    colors: list[list[int]] = []
    for chunk in raw.split(";"):
        chunk = chunk.strip()
        if not chunk:
            continue
        parts = [int(x.strip()) for x in chunk.split(",")]
        if len(parts) not in (3, 4) or any(p < 0 or p > 255 for p in parts):
            raise ValueError(f"Invalid RGB/RGBW color '{chunk}'. Expected R,G,B values 0..255.")
        colors.append(parts)
    return colors


def cmd_info(client: WledClient, _args: argparse.Namespace) -> int:
    info = client.get_json("/json/info")
    state = client.get_json("/json/state")
    cfg = client.get_json("/json/cfg")
    presets = client.get_json("/presets.json")

    leds = info.get("leds", {})
    tr_cfg = cfg.get("light", {}).get("tr", {})
    seg0 = (state.get("seg") or [{}])[0]

    non_zero_presets = {
        k: v for k, v in presets.items() if k.isdigit() and int(k) > 0 and isinstance(v, dict) and v
    }
    free_slot = find_lowest_free_slot(presets)

    print(f"Device: {info.get('name', 'WLED')} ({client.ip})")
    print(f"Version: {info.get('ver', '?')} | LEDs: {leds.get('count', '?')} (rgbw={leds.get('rgbw', False)})")
    print(
        f"Transitions: mode={tr_cfg.get('mode', '?')} dur={tr_cfg.get('dur', '?')}x100ms "
        f"| state.transition={state.get('transition', '?')}x100ms"
    )
    print(
        f"Live State: on={state.get('on')} bri={state.get('bri')} ps={state.get('ps')} "
        f"pl={state.get('pl')} seg0=(fx={seg0.get('fx')}, pal={seg0.get('pal')}, "
        f"sx={seg0.get('sx')}, ix={seg0.get('ix')}, col={seg0.get('col')})"
    )
    print(f"Saved Presets: {len(non_zero_presets)} | Lowest free slot: {free_slot}")
    return 0


def cmd_effects(client: WledClient, args: argparse.Namespace) -> int:
    effects: list[str] = client.get_json("/json/effects")
    needle = (args.filter or "").lower()
    for idx, name in enumerate(effects):
        if needle and needle not in name.lower():
            continue
        print(f"{idx:3d}: {name}")
    return 0


def cmd_palettes(client: WledClient, args: argparse.Namespace) -> int:
    palettes: list[str] = client.get_json("/json/palettes")
    needle = (args.filter or "").lower()
    for idx, name in enumerate(palettes):
        if needle and needle not in name.lower():
            continue
        print(f"{idx:3d}: {name}")
    return 0


def cmd_presets(client: WledClient, args: argparse.Namespace) -> int:
    presets: dict[str, Any] = client.get_json("/presets.json")
    needle = (args.tag or "").lower()
    rows: list[tuple[int, dict[str, Any]]] = []
    for k, v in presets.items():
        if not k.isdigit() or int(k) <= 0 or not isinstance(v, dict) or not v:
            continue
        name = str(v.get("n", ""))
        if needle and needle not in name.lower():
            continue
        rows.append((int(k), v))
    rows.sort(key=lambda item: item[0])

    if not rows:
        print("No matching presets found.")
        return 0

    for slot, p in rows:
        name = p.get("n", "<unnamed>")
        if "playlist" in p:
            print(f"{slot:3d}: {name} [PLAYLIST]")
            continue
        seg0 = (p.get("seg") or [{}])[0]
        print(
            f"{slot:3d}: {name} (bri={p.get('bri', '?')}, fx={seg0.get('fx', '?')}, "
            f"pal={seg0.get('pal', '?')}, sx={seg0.get('sx', '?')}, ix={seg0.get('ix', '?')})"
        )
    return 0


def build_preview_payload(args: argparse.Namespace) -> dict[str, Any]:
    if args.json:
        payload = json.loads(args.json)
        if not isinstance(payload, dict):
            raise ValueError("--json must decode to a JSON object")
    else:
        payload = {}

    payload.setdefault("on", True)
    payload["v"] = True
    if args.tt is not None:
        payload["tt"] = args.tt
    if args.bri is not None:
        payload["bri"] = args.bri

    seg_updates: dict[str, Any] = {}
    if args.fx is not None:
        seg_updates["fx"] = args.fx
    if args.pal is not None:
        seg_updates["pal"] = args.pal
    if args.sx is not None:
        seg_updates["sx"] = args.sx
    if args.ix is not None:
        seg_updates["ix"] = args.ix
    if args.c1 is not None:
        seg_updates["c1"] = args.c1
    if args.c2 is not None:
        seg_updates["c2"] = args.c2
    if args.c3 is not None:
        seg_updates["c3"] = args.c3
    if args.o1 is not None:
        seg_updates["o1"] = args.o1
    if args.col is not None:
        seg_updates["col"] = parse_colors(args.col)

    if seg_updates:
        segs = payload.get("seg")
        if isinstance(segs, list) and segs and isinstance(segs[0], dict):
            segs[0].update(seg_updates)
        else:
            seg_updates.setdefault("id", 0)
            payload["seg"] = [seg_updates]

    return payload


def cmd_preview(client: WledClient, args: argparse.Namespace) -> int:
    payload = build_preview_payload(args)
    resp = client.post_state(payload)
    seg0 = (resp.get("seg") or [{}])[0]
    print(
        f"Preview active: on={resp.get('on')} bri={resp.get('bri')} ps={resp.get('ps')} "
        f"fx={seg0.get('fx')} pal={seg0.get('pal')} sx={seg0.get('sx')} ix={seg0.get('ix')}"
    )
    return 0


def validate_preset_name(name: str) -> None:
    stripped = name.strip()
    if not stripped:
        raise ValueError("Preset name cannot be empty.")
    byte_len = len(stripped.encode("utf-8"))
    if byte_len > MAX_PRESET_NAME_BYTES:
        raise ValueError(
            f"Preset name '{name}' is {byte_len} bytes; WLED truncates names above {MAX_PRESET_NAME_BYTES} bytes."
        )


def cmd_save(client: WledClient, args: argparse.Namespace) -> int:
    validate_preset_name(args.name)
    presets = client.get_json("/presets.json")
    slot = args.slot if args.slot is not None else find_lowest_free_slot(presets)
    if not (1 <= slot <= MAX_PRESET_SLOT):
        raise ValueError(f"Slot must be between 1 and {MAX_PRESET_SLOT}")

    payload: dict[str, Any] = json.loads(args.json) if args.json else {}
    if not isinstance(payload, dict):
        raise ValueError("--json must decode to a JSON object")

    payload["psave"] = slot
    payload["n"] = args.name
    payload["ib"] = not args.no_ib
    payload["sb"] = not args.no_sb
    if args.json:
        payload.setdefault("on", True)

    client.post_state(payload)
    time.sleep(0.25)
    updated = client.get_json("/presets.json")
    saved = updated.get(str(slot))
    if not isinstance(saved, dict) or saved.get("n") != args.name:
        raise RuntimeError(f"Verification failed: slot {slot} in /presets.json is {saved!r}")
    print(f"Saved preset slot {slot}: {args.name}")
    return 0


def cmd_load(client: WledClient, args: argparse.Namespace) -> int:
    payload = {"on": True, "ps": args.slot, "tt": args.tt, "v": True}
    resp = client.post_state(payload)
    print(f"Loaded slot {args.slot} (tt={args.tt}): on={resp.get('on')} ps={resp.get('ps')} bri={resp.get('bri')}")
    return 0


def cmd_rename(client: WledClient, args: argparse.Namespace) -> int:
    validate_preset_name(args.name)
    presets = client.get_json("/presets.json")
    existing = presets.get(str(args.slot))
    if not isinstance(existing, dict) or not existing:
        raise RuntimeError(f"Preset slot {args.slot} does not exist")
    if "playlist" in existing:
        raise RuntimeError(f"Slot {args.slot} is a playlist; rename playlists directly in WLED UI")

    payload = dict(existing)
    payload["psave"] = args.slot
    payload["n"] = args.name
    payload["ib"] = "bri" in existing
    payload["sb"] = "seg" in existing
    client.post_state(payload)
    time.sleep(0.25)
    updated = client.get_json("/presets.json")
    if updated.get(str(args.slot), {}).get("n") != args.name:
        raise RuntimeError(f"Rename verification failed for slot {args.slot}")
    print(f"Renamed slot {args.slot} to '{args.name}'")
    return 0


def cmd_delete(client: WledClient, args: argparse.Namespace) -> int:
    client.post_state({"pdel": args.slot})
    print(f"Deleted preset slot {args.slot}")
    return 0


def cmd_backup(client: WledClient, args: argparse.Namespace) -> int:
    presets = client.get_json("/presets.json")
    out_path = Path(args.out)
    out_path.write_text(json.dumps(presets, indent=2) + "\n", encoding="utf-8")
    count = sum(1 for k, v in presets.items() if k.isdigit() and int(k) > 0 and isinstance(v, dict) and v)
    print(f"Backed up {count} presets to {out_path}")
    return 0


def cmd_restore(client: WledClient, args: argparse.Namespace) -> int:
    in_path = Path(args.input)
    presets = json.loads(in_path.read_text(encoding="utf-8"))
    if not isinstance(presets, dict):
        raise ValueError("Backup file must contain a JSON object")

    prior_state = client.get_json("/json/state")
    restored = 0
    for key in sorted((k for k in presets if k.isdigit() and int(k) > 0), key=int):
        entry = presets[key]
        if not isinstance(entry, dict) or not entry or "playlist" in entry:
            continue
        payload = dict(entry)
        payload["psave"] = int(key)
        payload.setdefault("ib", True)
        payload.setdefault("sb", True)
        client.post_state(payload)
        restored += 1
        time.sleep(0.25)

    restore_prior_state(client, prior_state)
    print(f"Restored {restored} presets from {in_path}")
    return 0


def restore_prior_state(client: WledClient, prior_state: dict[str, Any]) -> None:
    if not prior_state.get("on", False):
        client.post_state({"on": False, "tt": 0})
        return
    ps = prior_state.get("ps", -1)
    if isinstance(ps, int) and ps > 0:
        client.post_state({"on": True, "ps": ps, "tt": 0})
    else:
        restore_payload = {
            "on": True,
            "bri": prior_state.get("bri", 255),
            "tt": 0,
        }
        if "seg" in prior_state:
            restore_payload["seg"] = prior_state["seg"]
        client.post_state(restore_payload)


def cmd_seed(client: WledClient, args: argparse.Namespace) -> int:
    all_starters = build_starter_presets()
    tag = args.tag.lower()
    if tag == "evening":
        selected = [(n, p) for n, p in all_starters if n.startswith("Evening - ")]
    elif tag == "christmas":
        selected = [(n, p) for n, p in all_starters if n.startswith("Christmas - ")]
    else:
        selected = all_starters

    existing_presets = client.get_json("/presets.json")
    existing_names = {
        str(v.get("n", "")).strip().lower()
        for k, v in existing_presets.items()
        if k.isdigit() and int(k) > 0 and isinstance(v, dict) and v.get("n")
    }

    to_write: list[tuple[int, str, dict[str, Any]]] = []
    working_presets = dict(existing_presets)
    for name, body in selected:
        if name.lower() in existing_names:
            print(f"Skip existing: {name}")
            continue
        slot = find_lowest_free_slot(working_presets)
        working_presets[str(slot)] = {"n": name}
        to_write.append((slot, name, body))

    if not to_write:
        print("All selected starter presets already exist on WLED.")
        return 0

    if args.dry_run:
        for slot, name, _ in to_write:
            print(f"[dry-run] Would save slot {slot}: {name}")
        return 0

    prior_state = client.get_json("/json/state")
    try:
        for slot, name, body in to_write:
            payload = dict(body)
            payload["psave"] = slot
            payload["n"] = name
            payload["ib"] = True
            payload["sb"] = True
            payload["tt"] = 0
            client.post_state(payload)
            print(f"Seeded slot {slot}: {name}")
            time.sleep(0.25)
    finally:
        restore_prior_state(client, prior_state)

    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Manage kitchen cabinet WLED presets.")
    parser.add_argument("--ip", default=load_default_ip(), help="WLED device IP (default from appsettings.json)")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("info", help="Show WLED device, transition config, live state, and preset summary").set_defaults(func=cmd_info)

    p_fx = sub.add_parser("effects", help="List live WLED effect IDs and names")
    p_fx.add_argument("--filter", help="Case-insensitive name filter")
    p_fx.set_defaults(func=cmd_effects)

    p_pal = sub.add_parser("palettes", help="List live WLED palette IDs and names")
    p_pal.add_argument("--filter", help="Case-insensitive name filter")
    p_pal.set_defaults(func=cmd_palettes)

    p_pr = sub.add_parser("presets", help="List saved WLED presets")
    p_pr.add_argument("--tag", help="Case-insensitive tag filter (e.g., Christmas, Evening)")
    p_pr.set_defaults(func=cmd_presets)

    p_prev = sub.add_parser("preview", help="Push a live effect/color preview without saving")
    p_prev.add_argument("--json", help="Raw JSON state object for /json/state")
    p_prev.add_argument("--fx", type=int, help="Effect ID")
    p_prev.add_argument("--pal", type=int, help="Palette ID")
    p_prev.add_argument("--sx", type=int, help="Speed (0..255)")
    p_prev.add_argument("--ix", type=int, help="Intensity (0..255)")
    p_prev.add_argument("--bri", type=int, help="Brightness (1..255)")
    p_prev.add_argument("--col", help="Semicolon-separated RGB colors, e.g. '255,140,30;40,10,0'")
    p_prev.add_argument("--c1", type=int, help="Custom slider 1 (0..255)")
    p_prev.add_argument("--c2", type=int, help="Custom slider 2 (0..255)")
    p_prev.add_argument("--c3", type=int, help="Custom slider 3 (0..31)")
    p_prev.add_argument("--o1", action=argparse.BooleanOptionalAction, default=None, help="Option 1 flag")
    p_prev.add_argument("--tt", type=int, default=15, help="Transition time in 100ms units (default: 15)")
    p_prev.set_defaults(func=cmd_preview)

    p_save = sub.add_parser("save", help="Save live state or --json payload as a named WLED preset")
    p_save.add_argument("--name", required=True, help="Preset name including season tag (e.g. 'Christmas - Cozy Ember')")
    p_save.add_argument("--slot", type=int, help="Explicit slot ID (1..250); defaults to lowest free slot")
    p_save.add_argument("--json", help="Optional JSON state payload to apply and save atomically")
    p_save.add_argument("--no-ib", action="store_true", help="Do not include brightness in saved preset")
    p_save.add_argument("--no-sb", action="store_true", help="Do not save segment bounds")
    p_save.set_defaults(func=cmd_save)

    p_load = sub.add_parser("load", help="Load a saved preset slot with optional crossfade")
    p_load.add_argument("--slot", type=int, required=True, help="Preset slot ID")
    p_load.add_argument("--tt", type=int, default=25, help="Transition time in 100ms units (default: 25)")
    p_load.set_defaults(func=cmd_load)

    p_ren = sub.add_parser("rename", help="Rename an existing preset slot")
    p_ren.add_argument("--slot", type=int, required=True, help="Preset slot ID")
    p_ren.add_argument("--name", required=True, help="New preset name")
    p_ren.set_defaults(func=cmd_rename)

    p_del = sub.add_parser("delete", help="Delete a preset slot")
    p_del.add_argument("--slot", type=int, required=True, help="Preset slot ID to delete")
    p_del.set_defaults(func=cmd_delete)

    p_bak = sub.add_parser("backup", help="Download /presets.json to a local file")
    p_bak.add_argument("--out", default="wled_presets_backup.json", help="Output JSON path")
    p_bak.set_defaults(func=cmd_backup)

    p_res = sub.add_parser("restore", help="Restore presets from a backup JSON file")
    p_res.add_argument("--in", dest="input", required=True, help="Backup JSON path")
    p_res.set_defaults(func=cmd_restore)

    p_seed = sub.add_parser("seed", help="Seed starter Evening/Christmas presets onto WLED without overwriting existing names")
    p_seed.add_argument("--tag", choices=["Evening", "Christmas", "All"], default="All")
    p_seed.add_argument("--dry-run", action="store_true", help="Print what would be seeded without modifying WLED")
    p_seed.set_defaults(func=cmd_seed)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    client = WledClient(args.ip)
    try:
        return args.func(client, args)
    except (RuntimeError, ValueError, json.JSONDecodeError) as exc:
        print(f"Error: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
