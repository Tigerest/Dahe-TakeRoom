# 大河录歌房

一款 Windows 上的本地翻唱录音工具。拖入伴奏、戴上耳机、按 **R** 开唱，每唱一遍都会留下独立干声和快速试听。录完可以把选段、修音和混音交给 Codex。

**[下载 Windows x64 便携版](https://github.com/Tigerest/Dahe-TakeRoom/releases/latest/download/Dahe-TakeRoom-win-x64.zip)**　·　[更新日志](https://github.com/Tigerest/Dahe-TakeRoom/releases/latest)　·　[快速上手](快速上手.txt)　·　[内置 Skill](skills/dahe-takeroom/SKILL.md)

![大河录歌房的录音和试听界面，使用模拟歌曲演示](docs/studio.png)

## 录一首歌

1. 下载 ZIP，解压到可写的独立文件夹，打开 **大河录歌房.exe**。程序自带 .NET 运行时，第一次启动会在旁边创建 `录音库`。
2. 拖入伴奏或点「清唱」。选麦克风、输入通道和耳机，试麦时唱最响的一句。试麦不保存。需要耳返时用声卡的直通监听。
3. 按 **R** 开始，再按 **R** 或空格保存。点波形可从中间补录。每一遍都保留单声道 32 位浮点 WAV、录音参数和快速试听 MP3。单次录音与单个导入文件上限为 30 分钟。
4. 在「录音」「成品」「原唱」分页试听。播放时点其他版本可在相同位置比较。点星标记喜欢的遍次，误删可从本曲回收站恢复。原唱只用于参考。

常用格式可以用 Windows 自带的媒体组件。遇到系统无法解码的音频或视频，可把 [FFmpeg](https://ffmpeg.org/download.html) 的 `ffmpeg.exe` 和 `ffprobe.exe` 放进程序旁的 `tools` 目录，或加入 PATH。便携包未包含 FFmpeg。

## 边看边唱

![大河录歌房逐字提词器，使用模拟歌词演示](docs/lyrics.png)

| 操作 | 用法 |
| --- | --- |
| L / F11 | 开关提词器 / 弹出可置顶的大字窗 |
| 上下键、F | 手动翻句、恢复跟随 |
| T、退格 | 打点模式下标记或撤销 |
| 空格、Home、左右键 | 试听时播放或暂停、回到开头、前后跳 5 秒 |

支持 LRC、SRT、VTT、TXT。首句前自动倒数。逐字时间可以来自增强 LRC、随曲标注或手动打点，只有句首时间时按句估算。某句跟不准，点「调节 → 校准本句」。有标注的日文歌曲可在汉字上显示平假名，在英文上显示连读片假名。

## 用 Codex 配词和做后期

录音和试听可以独立使用。要使用智能辅助，另行安装并登录 Codex，点左下角 **Codex Skill 安装**，打开 Codex 新对话，选择录歌房所在文件夹。安装后若没看到 Skill，可重启 Codex。

例如，可以直接发送下面任意一句。

> 用 $dahe-takeroom 给这首歌配逐字歌词。我已经加了伴奏和原唱，英文按实际连读标片假名。

> 听一下刚录的三遍。哪一遍情绪最好？只列值得补录的句子，告诉我从哪一秒开始。

> 第二遍做主体，从其他遍补咬字。保留自然的颤音和换气，修音、混音后另存一版，给我听副歌的前后对比。

- 纯伴奏无法确定原词。配词时请提供歌名、歌词、人声或字幕等依据。程序不会自动联网搜索歌词。
- Skill 安装在 `$CODEX_HOME/skills/dahe-takeroom`，未设置时使用用户目录下的 `.codex/skills/dahe-takeroom`。同名旧版会备份到 Codex 目录下的 `skill-backups`。本机的 `library.json` 指向这次安装时的库，挪动文件夹后重装一次即可。
- 附带的库检查和歌词工具需要 Python 3.10+。基础试混脚本还需要 PATH 中的 FFmpeg 和 ffprobe。逐音修正、编和声和精细混音需要 Codex 根据素材及本机工具实际处理。成品放在该曲 `后期` 目录，点「我的歌曲」旁的刷新按钮即可试听。

## 数据与更新

录音库在本机。录音、安装 Skill 和更新程序都不会上传歌曲。主动使用 Codex 时，传给它的素材由你选择的 Codex 环境处理。备份请复制整份 `录音库` 及可能引用的外部音频。

点「检查更新」读取本仓库最新正式版。可查看更新日志、拉取对应标签的源码，或确认下载发布包。更新器校验 GitHub 提供的 SHA-256、程序名和版本，只替换程序并保留旧版备份。退出再打开后生效，需要同步 Skill 时再点一次安装。

## 从源码构建

在 Windows x64 上准备 .NET 10 SDK 和 PowerShell 7。开发版在自己的输出目录使用独立录音库。

```powershell
dotnet run --project .\TakeRoom.csproj
dotnet run --project .\tests\Smoke.csproj -c Release
pwsh -File .\package.ps1
```

打包脚本构建自包含版本，加入运行时声明和快速上手说明，再用临时录音库验证媒体处理、恢复录音、Skill 安装与更新包校验。ZIP 与 SHA-256 文件位于 `bin/release-*/`。

音频设备和媒体处理使用 NAudio。详见 [第三方声明](ThirdPartyNotices.txt)。
