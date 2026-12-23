"""Read TakeRoom projects, or preview/apply a checked LRC. Python 3.10+."""
import argparse
import datetime
import json
import math
import os
import re
import sys
import uuid
from pathlib import Path

if sys.stdout.encoding:
    sys.stdout.reconfigure(encoding="utf-8")


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def library(override=None):
    if override:
        root = Path(override).expanduser().resolve()
    elif (Path.cwd() / "录音库").is_dir():
        root = Path.cwd() / "录音库"
    elif Path.cwd().name == "录音库":
        root = Path.cwd()
    elif (Path.cwd() / "歌曲.json").is_file():
        root = Path.cwd().parent
    else:
        hint = Path(__file__).resolve().parents[1] / "library.json"
        if not hint.is_file():
            raise ValueError("请用 --library 指定录音库目录")
        root = Path(load(hint)["root"])
    if not root.is_dir():
        raise ValueError("找不到录音库，请检查 --library")
    return root.resolve()


def songs(root):
    for entry in sorted(root.iterdir()):
        if entry.is_dir() and (entry / "歌曲.json").is_file() and entry.resolve().parent == root:
            yield entry


def select(root, name):
    matches = [p for p in songs(root) if p.name == name]
    if len(matches) != 1:
        raise ValueError("请用 list 核对歌曲文件夹名")
    return matches[0]


def takes(folder):
    for cfg in sorted((folder / "录音").glob("*/录音.json")):
        data = load(cfg)
        raw = cfg.parent / "原始人声.wav"
        shift = float(data.get("RawStartSeconds", 0)) + int(data.get("NudgeMs", 0)) / 1000
        if not math.isfinite(shift):
            raise ValueError("无效时间偏移")
        yield data, raw, shift


def inspect(path):
    song = load(path / "歌曲.json")
    result = {"folder": path.name, "name": song.get("Name"), "backing": song.get("Backing"),
              "references": [p.name for p in (path / "原唱").glob("*") if p.is_file() and p.suffix.lower() != ".json"],
              "masters": [p.name for p in (path / "后期").glob("*") if p.is_file()],
              "linked": song.get("Mixes", []), "favorites": song.get("Favorites", []), "takes": []}
    for meta, raw, shift in takes(path):
        info = {k: meta.get(k) for k in ("Number", "Date", "LengthSeconds", "Finished", "Warning", "VocalPeak")}
        info.update(file=str(raw.relative_to(path)), exists=raw.is_file(), start_seconds=round(shift, 7))
        result["takes"].append(info)
    return result


def check_lrc(text):
    if len(text.encode("utf-16-le")) > 524288 or any(ord(c) < 32 and c not in "\n\t\r" for c in text):
        raise ValueError("歌词过长或含控制字符")
    stamp = r"(\d{1,3}):([0-5]\d)(?:[.](\d{1,3}))?"
    def ms(m):
        return (int(m[1])*60 + int(m[2]))*1000 + int((m[3] or "0").ljust(3, "0"))
    start, last, count = -1, -1, 0
    for number, raw in enumerate(text.splitlines(), 1):
        line = raw.strip()
        if not line or re.fullmatch(r"\[(ar|al|ti|au|by|length|re|ve|tool|id|language|artist|title|album|author|composer|lyricist):.*\]", line, re.I):
            continue
        m = re.match(r"\[" + stamp + r"\]", line, re.ASCII)
        if not m or len(line.encode("utf-16-le")) > 8192 or ms(m) <= start or ms(m) < last:
            raise ValueError(f"第 {number} 行需单个递增句首时间，不能与上句重叠")
        start = last = ms(m)
        body = line[m.end():].strip()
        if re.match(r"\[\d+:",body):
            raise ValueError("请将多时间标签拆成多行")
        for match in re.finditer("<" + stamp + ">", body, re.ASCII):
            if ms(match) < last:
                raise ValueError(f"第 {number} 行逐字时间倒退")
            last = ms(match)
        clean = re.sub("<" + stamp + ">", "", body, flags=re.ASCII)
        if not clean.strip() or re.search(r"[<>]", clean):
            raise ValueError(f"第 {number} 行内容或逐字标签有误")
        count += 1
    if not 1 <= count <= 5000:
        raise ValueError("需要 1 至 5000 行带时间的歌词")
    return count


def lyrics(path, source, apply):
    text = Path(source).read_text(encoding="utf-8-sig").strip()
    count = check_lrc(text)
    dest = path / "提词.json"
    old = dest.read_bytes() if dest.exists() else None
    data = json.loads(old.decode("utf-8-sig")) if old is not None else {}
    if not isinstance(data, dict):
        raise ValueError("请检查提词.json")
    result = dict(lines=count, target=str(dest), applied=False)
    if not apply or data.get("Text") == text:
        return result
    data.update(Text=text, Marks=[])
    nonce = uuid.uuid4().hex[:12]
    tmp = dest.with_name("提词." + nonce + ".tmp")
    try:
        with tmp.open("x", encoding="utf-8") as stream:
            json.dump(data, stream, ensure_ascii=False, indent=2)
        if old is not None:
            if dest.read_bytes() != old:
                raise ValueError("歌词已变更，请刷新后重试")
            backup = dest.with_name("提词.备份-" + datetime.date.today().isoformat() + "-" + nonce + ".json")
            with backup.open("xb") as stream:
                stream.write(old)
            result["backup"] = str(backup)
            os.replace(tmp, dest)
        elif os.name == "nt":
            tmp.rename(dest)
        else:
            os.link(tmp, dest)
        result["applied"] = True
    finally:
        tmp.unlink(missing_ok=True)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    for action in ("list", "inspect", "lyrics"):
        cmd = sub.add_parser(action)
        cmd.add_argument("--library")
        if action != "list":
            cmd.add_argument("--song", required=True)
        if action == "lyrics":
            cmd.add_argument("--lrc", required=True)
            cmd.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    root = library(args.library)
    if args.action == "list":
        value = dict(library=str(root), folders=[p.name for p in songs(root)])
    else:
        path = select(root, args.song)
        value = inspect(path) if args.action == "inspect" else lyrics(path, args.lrc, args.apply)
    print(json.dumps(value, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError) as error:
        raise SystemExit(str(error))
