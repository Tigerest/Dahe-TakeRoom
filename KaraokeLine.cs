using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TakeRoom;

// Keep the line laid out. Only the brushes of glyphs crossing the playback
// position change on a tick, including when the transport moves backwards.
internal sealed class KaraokeLine
{
    sealed class Glyph
    {
        readonly Run run;
        readonly Brush sung,rest;
        readonly double start,end;
        LinearGradientBrush? sweep;
        double prior=-1;
        public Glyph(Run run,Brush sung,Brush rest,double start,double end)
            => (this.run,this.sung,this.rest,this.start,this.end)=(run,sung,rest,start,end);
        public void Fill(double position)
        {
            double p=Math.Clamp((position-start)/(end-start),0,1);
            if(p==prior) return;
            prior=p;
            if(p<=0 || p>=1) { run.Foreground=p<=0?rest:sung; return; }
            sweep??=new LinearGradientBrush(((SolidColorBrush)sung).Color,((SolidColorBrush)rest).Color,
                new Point(0,0),new Point(1,0));
            sweep.GradientStops[0].Offset=Math.Max(0,p-.015);
            sweep.GradientStops[1].Offset=Math.Min(1,p+.015);
            if(run.Foreground!=sweep) run.Foreground=sweep;
        }
    }
    readonly List<Glyph> glyphs=new();
    public WordTiming Timing { get; }
    readonly Brush coral,mint,ink,dim;
    public KaraokeLine(WordTiming timing,Brush coral,Brush mint,Brush ink,Brush dim)
        =>(Timing,this.coral,this.mint,this.ink,this.dim)=(timing,coral,mint,ink,dim);
    public void Bind(TextBlock label,int offset=0,int? length=null,bool ruby=false)
    {
        string source=label.Text;
        int start=Array.BinarySearch(Timing.Offsets,offset);
        int end=Array.BinarySearch(Timing.Offsets,offset+(length??Timing.Text.Length));
        if(start<0 || end<=start) return;
        int lineBreak=source.IndexOf('\n');
        string text=lineBreak<0?source:source[..lineBreak];
        int[] pos=WordTiming.Split(text);
        double scale=(end-start)/(double)(pos.Length-1);
        label.Inlines.Clear();
        for(int i=0;i+1<pos.Length;i++) {
            var run=new Run(text[pos[i]..pos[i+1]]);
            label.Inlines.Add(run);
            glyphs.Add(new(run,ruby?mint:coral,ruby?dim:ink,start+i*scale,start+(i+1)*scale));
        }
        if(lineBreak>=0) label.Inlines.Add(new Run(source[lineBreak..]){Foreground=dim});
    }
    public void Paint(double position)
    {
        foreach(var glyph in glyphs) glyph.Fill(position);
    }
}
