"""Render one take on the song clock. No pitch correction or automatic comping."""
import argparse
import json
import math
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path

from studio import library, load, select, takes


def run(*cmd):
    return subprocess.run(cmd, check=True, stdout=subprocess.PIPE, encoding="utf-8").stdout


def gain(value):
    db = float(value)
    if not math.isfinite(db) or not -60 <= db <= 36:
        raise ValueError("增益应在 -60 到 36 dB 之间")
    return "0" if db <= -60 else f"{10**(db/20):.8f}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--library")
    parser.add_argument("--song", required=True)
    parser.add_argument("--take", type=int, required=True)
    parser.add_argument("--name", required=True, help="新版本名，不含扩展名")
    parser.add_argument("--voice-db", type=float)
    parser.add_argument("--music-db", type=float)
    args = parser.parse_args()
    folder = select(library(args.library),args.song)
    if not args.name.strip(" .") or re.search(r'[/\\:<>*?"|\x00-\x1f]', args.name):
        raise ValueError("请使用普通文件名")
    out = folder / "后期"
    out.mkdir(exist_ok=True)
    if out.resolve().parent != folder.resolve():
        raise ValueError("后期目录指向库外，已停止")
    dest = out / (args.name + ".wav")
    if dest.exists():
        raise FileExistsError("请使用新的版本名")
    matches = [t for t in takes(folder) if t[0].get("Number")==args.take]
    if len(matches)!=1:
        raise ValueError("找不到唯一录音，请用 inspect 查看遍次")
    meta, raw, offset = matches[0]
    if meta.get("Finished") is not True or not raw.is_file() or "RawStartSeconds" not in meta:
        raise ValueError("该遍录音未完成、缺少干声或起始时间")
    if abs(offset) > 1800:
        raise ValueError("时间偏移过大，请检查录音信息")
    if offset < 0 and 0 < float(meta.get("LengthSeconds",0)) <= -offset:
        raise ValueError("整段干声都在歌曲零点之前，请检查起始时间")
    backing = load(folder / "歌曲.json").get("Backing")
    if backing and not (folder / backing).is_file():
        raise FileNotFoundError("伴奏缺失")
    for tool in ("ffmpeg", "ffprobe"):
        if not shutil.which(tool):
            raise ValueError(f"请先安装 {tool} 并加入 PATH")
    music = gain(meta.get("BackingDb", -9) if args.music_db is None else args.music_db)
    voice = gain(meta.get("VoiceDb", 0) if args.voice_db is None else args.voice_db)
    frames = round(offset*48000)
    align = f"adelay={frames}S:all=1" if frames>=0 else f"atrim=start_sample={-frames},asetpts=PTS-STARTPTS"
    cmd = ["ffmpeg","-hide_banner","-nostdin","-v","error","-xerror","-n","-protocol_whitelist","file","-i",str(raw)]
    graph = (f"[0:a:0]aresample=48000,asetpts=PTS-STARTPTS,highpass=f=65,volume={voice},"
             "acompressor=threshold=0.20:ratio=2:attack=18:release=120,"
             f"pan=stereo|c0=c0|c1=c0,{align}[v];")
    if backing:
        cmd.extend(["-protocol_whitelist","file","-i",str(folder / backing)])
        graph += (f"[1:a:0]aresample=48000,asetpts=PTS-STARTPTS,aformat=channel_layouts=stereo,volume={music}[b];"
                  "[b][v]amix=inputs=2:duration=longest:normalize=0")
    else:
        graph += "[v]anull"
    graph += ",alimiter=limit=0.84:level=0:latency=1[master]"
    with tempfile.TemporaryDirectory(dir=out) as temp:
        temp_path = Path(temp)/"master.wav"
        run(*cmd, "-filter_complex", graph, "-map","[master]","-ar","48000","-c:a","pcm_s24le",str(temp_path))
        data = json.loads(run("ffprobe","-v","error","-of","json","-show_streams",str(temp_path)))["streams"][0]
        if (data["codec_name"],data["sample_rate"],data["channels"]) != ("pcm_s24le","48000",2) or float(data["duration"])<=0:
            raise ValueError("输出格式或长度异常")
        run("ffmpeg","-v","error","-xerror","-nostdin","-i",str(temp_path),"-f","null","-")
        if os.name=="nt":
            temp_path.rename(dest)
        else:
            os.link(temp_path,dest)
    print(json.dumps(dict(master=str(dest),take=args.take,offset_frames=frames,seconds=data["duration"],
                          warning=meta.get("Warning")),ensure_ascii=False))


if __name__=="__main__":
    try:
        main()
    except (OSError,ValueError,KeyError,subprocess.CalledProcessError) as error:
        raise SystemExit(str(error))
