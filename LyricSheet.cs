using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TakeRoom;

public sealed record Cue(double Seconds, string Text)
{
    // Indices here are text offsets, never byte offsets. Timings share the LRC clock.
    internal (int Index, int Ms)[] Anchors { get; init; } = Array.Empty<(int,int)>();
    internal int? EndMs { get; init; }
    public bool HasWordTime => Anchors.Length!=0;
}

public sealed class LyricSheet
{
    const int MaxChars = 256 * 1024, MaxRows = 5000, MaxLine = 4096;
    const string Clock = @"(?<m>[0-9]{1,3}):(?<s>[0-5]?[0-9])(?:[.,:](?<f>[0-9]{1,3}))?";
    static readonly Regex Timestamp = new(@"\G\[\s*" + Clock + @"\s*\]\s*");
    static readonly Regex Offset = new(@"^\[offset\s*:\s*([+-]?[0-9]{1,8})\s*\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Metadata = new(@"^\[(ar|al|ti|au|by|length|re|ve|tool|id|kana|language|offset|artist|title|album|author|composer|lyricist)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Subtitle = new(@"^(?:(?<h>[0-9]{1,2}):)?" + Clock + @"\s*-->\s*[0-9]+:");
    static readonly Regex WordTime = new(@"<(?:(?<h>[0-9]{1,2}):)?" + Clock + @">");
    static readonly Regex EndTime = new(@"-->\s*(?:(?<h>[0-9]{1,2}):)?" + Clock);
    static readonly Regex Markup = new(@"</?[a-zA-Z][^<>]*>");
    // A timed title card or instrumental cue ahead of the lyric isn't a vocal entry.
    static readonly Regex Intro = new(
        @"^\s*(?:[［\[【(（♪♫\s]*(?:前奏|间奏|間奏|后奏|後奏|尾奏|イントロ|intro|outro|instrumental)[］\]】)）♪♫\s]*|[♪♫\s]+|(?:作词|作曲|作詞|编曲|編曲|词|曲|演唱|歌手|制作人|lyrics|composer|artist)\s*[:：].*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static bool Vocal(string text) => !Intro.IsMatch(text);

    public IReadOnlyList<Cue> Lines { get; }
    public bool Timed { get; }
    public int FirstVocal { get; }

    LyricSheet(List<Cue> lines, bool timed)
    {
        Lines = lines.AsReadOnly();
        Timed = timed;
        FirstVocal = lines.FindIndex(cue => !Intro.IsMatch(cue.Text));
    }

    public int At(double seconds)
    {
        if (!Timed) return -1;
        int left = 0, right = Lines.Count;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (Lines[mid].Seconds <= seconds) left = mid + 1;
            else right = mid;
        }
        return left - 1;
    }

    static InvalidDataException TooLong() => new("歌词过长，请分段导入。单次最多 5000 行、约 26 万字，每句最多 4096 字。");

    static string Validate(string text)
    {
        if (text.Length > MaxChars) throw TooLong();
        if (text.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c)))
            throw new InvalidDataException("歌词含有无法显示的字符，请导入文本文件或粘贴歌词。");
        return text;
    }

    public static string ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 4 * MaxChars + 4) throw TooLong();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            ReadOnlySpan<byte> data = bytes;
            if (data.StartsWith(Encoding.UTF8.Preamble))
                return Validate(new UTF8Encoding(false, true).GetString(data[3..]));
            if (data.StartsWith(Encoding.Unicode.Preamble) || data.StartsWith(Encoding.BigEndianUnicode.Preamble))
                return Validate(new UnicodeEncoding(bytes[0] == 0xfe, false, true).GetString(data[2..]));
            try { return Validate(new UTF8Encoding(false, true).GetString(data)); }
            catch (DecoderFallbackException)
            {
                var chinese = CodePagesEncodingProvider.Instance.GetEncoding(54936,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (chinese == null) throw;
                return Validate(chinese.GetString(data));
            }
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("无法识别歌词编码，请将文件另存为 UTF-8 再导入。");
        }
    }

    static int Milliseconds(Match match)
    {
        int Number(string name) => match.Groups[name].Success
            ? int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture) : 0;
        int seconds = Number("h") * 3600 + Number("m") * 60 + Number("s");
        return seconds * 1000 + Number("f") * (match.Groups["f"].Length switch { 1 => 100, 2 => 10, _ => 1 });
    }

    public static LyricSheet Parse(string? text)
    {
        string[] lines = Validate(text ?? "").TrimStart('\uFEFF').ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length > MaxRows * 4 + 1 || lines.Any(l => l.Length > MaxLine)) throw TooLong();
        var timed = new List<(int Ms, string Text, (int Index,int Ms)[] Anchors, int? End)>();
        var plain = new List<Cue>();
        int offsetMs = 0, chars = 0;

        void Add(int ms, string raw, int? end=null, int? original=null)
        {
            var marks=new List<(int Index,int Ms)>();
            var clean=new StringBuilder();
            int from=0;
            foreach(Match tag in WordTime.Matches(raw)) {
                clean.Append(raw,from,tag.Index-from);
                marks.Add((clean.Length,Milliseconds(tag)+ms-(original??ms)));
                from=tag.Index+tag.Length;
            }
            clean.Append(raw,from,raw.Length-from);
            string full=clean.ToString(),words=full.Trim();
            if (words.Length == 0) return;
            int skip=full.Length-full.TrimStart().Length;
            // A corrupt inline timeline must not make a usable line disappear.
            int prior=ms;
            bool good=true;
            foreach(var mark in marks) {
                if(mark.Ms<prior) { good=false; break; }
                prior=mark.Ms;
            }
            // Repeated LRC timestamps can expand one line into many cues.
            chars += raw.Length;
            if (timed.Count >= MaxRows || chars > MaxChars || words.Length > MaxLine) throw TooLong();
            timed.Add((ms,words,good?marks.Select(p=>(Math.Clamp(p.Index-skip,0,words.Length),p.Ms)).ToArray():Array.Empty<(int,int)>(),end));
        }

        if (lines.Any(Subtitle.IsMatch))
        {
            // Accept SRT and WebVTT. Skip the optional cue IDs and use cue starts.
            for (int i = 0; i < lines.Length; i++)
            {
                var stamp = Subtitle.Match(lines[i]);
                if (!stamp.Success) continue;
                var end = EndTime.Match(lines[i]);
                var body = new List<string>();
                while (i + 1 < lines.Length && lines[i+1].Length > 0 && !Subtitle.IsMatch(lines[i+1]))
                {
                    string words = WebUtility.HtmlDecode(Markup.Replace(lines[++i], "")).Trim();
                    if (words.Length > 0) body.Add(words);
                }
                Add(Milliseconds(stamp), string.Join("\n", body),end.Success?Milliseconds(end):null);
            }
        }
        else
        {
            foreach (string line in lines)
            {
                if (line.Length == 0) continue;
                var offset = Offset.Match(line);
                if (offset.Success) { offsetMs = int.Parse(offset.Groups[1].Value, CultureInfo.InvariantCulture); continue; }
                if (Metadata.IsMatch(line)) continue;
                var stamps = Timestamp.Matches(line);
                if (stamps.Count == 0)
                {
                    if (plain.Count >= MaxRows) throw TooLong();
                    plain.Add(new Cue(0, line));
                    continue;
                }
                var last = stamps[^1];
                var words = line[(last.Index + last.Length)..].Trim();
                foreach (Match stamp in stamps) Add(Milliseconds(stamp),words,original:Milliseconds(stamps[0]));
            }
        }
        if (timed.Count == 0) return new LyricSheet(plain, false);

        var cues = new List<Cue>();
        foreach (var group in timed.GroupBy(x => x.Ms).OrderBy(g => g.Key))
        {
            var words = string.Join("\n", group.Select(x => x.Text).Distinct(StringComparer.Ordinal));
            if (words.Length > MaxLine) throw TooLong();
            // A positive LRC offset advances the lyrics relative to the music.
            var first=group.First();
            cues.Add(new Cue((group.Key - offsetMs) / 1000d, words) {
                Anchors=first.Anchors.Select(x=>(x.Index,x.Ms-offsetMs)).ToArray(),
                EndMs=first.End-offsetMs
            });
        }
        return new LyricSheet(cues, true);
    }
}
