using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace TakeRoom;

// Keep pronunciation separate from the actual cue so editing, seeking and export use the original text.
internal static class Furigana
{
    internal record Part(string Text,string? Kana=null,int Offset=0);
    static readonly Regex Token=new(@"\{([^{}|\r\n]+)\|([ぁ-ゖァ-ヺーゝゞ]{1,64})\}(?:（([ぁ-ゖァ-ヺーゝゞ]{1,64})）)?");
    static readonly FontFamily Japanese=new("Meiryo, Yu Gothic UI, Microsoft YaHei UI");
    static readonly XmlLanguage Language=XmlLanguage.GetLanguage("ja-JP");

    static string Hiragana(string word) => string.Concat(word.Select(c=>c is >= 'ァ' and <= 'ヶ' ? (char)(c-96) : c));
    internal static Dictionary<string,Part[]> Load(string folder)
    {
        var result=new Dictionary<string,Part[]>();
        string file=Path.Combine(folder,"假名.json");
        if (!File.Exists(file) || Library.Load<Dictionary<string,string>>(file) is not { } table) return result;
        foreach(var (original,markup) in table)
        {
            if(string.IsNullOrEmpty(markup) || markup.Length>8192 || original.Contains('\n')) continue;
            // Ignore annotations left over from a different lyric or a partially edited line.
            string Plain(Match m) => m.Groups[1].Value+(m.Groups[3].Success?"（"+m.Groups[3].Value+"）":"");
            if(!Token.IsMatch(markup) || Token.Replace(markup,Plain)!=original) continue;
            var parts=new List<Part>();
            int pos=0,offset=0;
            foreach(Match m in Token.Matches(markup))
            {
                if(m.Index>pos) {
                    parts.Add(new(markup[pos..m.Index],null,offset));
                    offset+=m.Index-pos;
                }
                string kana=m.Groups[2].Value;
                bool duplicate=m.Groups[3].Success && Hiragana(m.Groups[3].Value)==Hiragana(kana);
                int length=m.Groups[1].Length;
                parts.Add(new(m.Groups[1].Value,kana,offset));
                // Some LRC files already include the same reading in parentheses.
                if(m.Groups[3].Success && !duplicate)
                    parts.Add(new("（"+m.Groups[3].Value+"）",null,offset+length));
                offset+=Plain(m).Length;
                pos=m.Index+m.Length;
            }
            if(pos<markup.Length) parts.Add(new(markup[pos..],null,offset));
            result.Add(original,parts.ToArray());
        }
        return result;
    }

    internal static FrameworkElement Line(Part[] parts,double size,bool hot,Brush ink,Brush reading,KaraokeLine? sweep=null)
    {
        var row=new StackPanel { Orientation=Orientation.Horizontal, Language=Language };
        TextBlock Label(string text,double em,Brush brush) => new() {
            Text=text, FontFamily=Japanese, FontSize=em, Foreground=brush,
            FontWeight=hot ? FontWeights.Bold : FontWeights.Normal,
            TextAlignment=TextAlignment.Center, TextTrimming=TextTrimming.None,
            LineStackingStrategy=LineStackingStrategy.BlockLineHeight, LineHeight=em*1.21,
            VerticalAlignment=VerticalAlignment.Bottom
        };
        foreach(var part in parts)
        {
            var body=Label(part.Text,size,ink);
            sweep?.Bind(body,part.Offset,part.Text.Length);
            if(part.Kana==null) { row.Children.Add(body); continue; }
            var word=new StackPanel { VerticalAlignment=VerticalAlignment.Bottom };
            var ruby=Label(part.Kana,size*.51,reading);
            sweep?.Bind(ruby,part.Offset,part.Text.Length,true);
            ruby.Margin=new Thickness(size*.055,0,size*.055,0);
            word.Children.Add(ruby);
            word.Children.Add(body);
            row.Children.Add(word);
        }
        AutomationProperties.SetName(row,string.Concat(parts.Select(p=>p.Kana??p.Text)));
        return row;
    }
}
