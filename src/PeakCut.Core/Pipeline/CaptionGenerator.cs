using System.Globalization;
using System.Text;

namespace PeakCut.Core.Pipeline;

public sealed record CaptionChunk(IReadOnlyList<Word> Words);

/// <summary>
/// Generates viral 1-to-3-word ASS captions in 4 creator-ready themes (ViralYellow, PeakBlue,
/// CleanMinimal, HormoziGreen) plus an optional top Hook Banner for the first 3.5 seconds.
/// </summary>
public static class CaptionGenerator
{
    public static string GenerateAss(
        Transcript transcript,
        ClipCandidate clip,
        LayoutMode layout,
        bool includeHookBanner = true,
        CaptionTheme theme = CaptionTheme.ViralYellow)
    {
        var words = transcript.Words
            .Where(w => w.End > clip.Start + 0.02 && w.Start < clip.End - 0.02)
            .Select(w => w with
            {
                Start = Math.Max(0, w.Start - clip.Start),
                End = Math.Max(0.05, Math.Min(clip.Duration, w.End - clip.Start))
            })
            .ToList();

        var chunks = ChunkWords(words, maxWords: 3, maxChars: 18, maxGap: 0.45);
        int captionMarginV = layout == LayoutMode.Streamer ? 1050 : 480;

        var resolvedTheme = theme == CaptionTheme.Auto ? CaptionTheme.ViralYellow : theme;
        // ASS colors are &H00BBGGRR
        var (font, fontSize, borderStyle, outline, shadow, activeBgr, uppercase) = resolvedTheme switch
        {
            CaptionTheme.PeakBlue => ("Arial Black", 76, 1, 7, 3, "&H00FE6432&", true),      // #3264FE peak blue
            CaptionTheme.HormoziGreen => ("Arial Black", 82, 1, 8, 4, "&H005EE522&", true),  // #22E55E neon green
            CaptionTheme.CleanMinimal => ("Segoe UI Semibold", 62, 3, 14, 0, "&H0000E5FF&", false),
            _ => ("Arial Black", 76, 1, 7, 3, "&H0000E5FF&", true)                          // #FFE500 viral yellow
        };

        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("PlayResX: 1080");
        sb.AppendLine("PlayResY: 1920");
        sb.AppendLine("WrapStyle: 2");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        var backCol = theme == CaptionTheme.CleanMinimal ? "&HC80B0D12" : "&H80000000";
        var outCol = theme == CaptionTheme.CleanMinimal ? "&HC80B0D12" : "&H00000000";
        sb.AppendLine($"Style: Viral,{font},{fontSize},&H00FFFFFF,{activeBgr},{outCol},{backCol},-1,0,0,0,100,100,1,0,{borderStyle},{outline},{shadow},2,60,60,{captionMarginV},1");
        sb.AppendLine("Style: Hook,Segoe UI Semibold,50,&H00FFFFFF,&H00FFFFFF,&H00120D0B,&HD8120D0B,-1,0,0,0,100,100,0,0,3,18,0,8,90,90,130,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        if (includeHookBanner && !string.IsNullOrWhiteSpace(clip.Hook))
        {
            double hookEnd = Math.Min(3.5, clip.Duration);
            sb.AppendLine($"Dialogue: 1,{Fmt(0)},{Fmt(hookEnd)},Hook,,0,0,0,,{{\\fad(120,250)}}{Escape(clip.Hook.Trim())}");
        }

        foreach (var chunk in chunks)
        {
            for (int active = 0; active < chunk.Words.Count; active++)
            {
                var w = chunk.Words[active];
                double t0 = w.Start;
                double t1 = active + 1 < chunk.Words.Count
                    ? Math.Max(w.End, chunk.Words[active + 1].Start)
                    : w.End;
                if (t1 <= t0 + 0.02) t1 = t0 + 0.08;

                var line = new StringBuilder();
                for (int i = 0; i < chunk.Words.Count; i++)
                {
                    if (i > 0) line.Append(' ');
                    var raw = uppercase ? chunk.Words[i].Text.ToUpperInvariant() : chunk.Words[i].Text;
                    var text = Escape(raw);
                    if (i == active)
                        line.Append($@"{{\c{activeBgr}\fscx108\fscy108}}").Append(text).Append(@"{\c&H00FFFFFF&\fscx100\fscy100}");
                    else
                        line.Append(text);
                }

                sb.AppendLine($"Dialogue: 0,{Fmt(t0)},{Fmt(t1)},Viral,,0,0,0,,{line}");
            }
        }

        return sb.ToString();
    }

    public static List<CaptionChunk> ChunkWords(IReadOnlyList<Word> words, int maxWords = 3, int maxChars = 18, double maxGap = 0.45)
    {
        var chunks = new List<CaptionChunk>();
        var cur = new List<Word>();
        int chars = 0;

        foreach (var w in words)
        {
            bool gap = cur.Count > 0 && (w.Start - cur[^1].End) > maxGap;
            bool punctBreak = cur.Count > 0 && cur[^1].Text.EndsWithAny('.', '?', '!');
            bool full = cur.Count >= maxWords || (cur.Count > 0 && chars + w.Text.Length + 1 > maxChars);

            if (cur.Count > 0 && (gap || punctBreak || full))
            {
                chunks.Add(new CaptionChunk(cur.ToList()));
                cur.Clear();
                chars = 0;
            }

            cur.Add(w);
            chars += w.Text.Length + 1;
        }

        if (cur.Count > 0) chunks.Add(new CaptionChunk(cur));
        return chunks;
    }

    private static bool EndsWithAny(this string s, params char[] chars) =>
        s.Length > 0 && chars.Contains(s[^1]);

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}").Replace("\r", "").Replace("\n", "\\N");

    internal static string Fmt(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:00}",
            (int)ts.TotalHours, ts.Minutes, ts.Seconds, ts.Milliseconds / 10);
    }
}
