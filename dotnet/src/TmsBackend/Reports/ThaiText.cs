using System.Text;

namespace TmsBackend.Reports;

/// <summary>
/// PDFsharp places Thai combining marks straight from the font's glyph table and
/// does no OpenType mark positioning, so a tone mark that follows an upper vowel
/// lands on top of it. Such tone marks are drawn separately, raised above the
/// vowel (internal/reports/thai.go).
/// </summary>
internal static class ThaiText
{
    /// <summary>How far, in font-size units, a lifted tone mark is raised.</summary>
    public const double LiftEm = 0.23;

    /// <summary><paramref name="Before"/> is the stripped text preceding the mark; its width gives the x offset.</summary>
    public readonly record struct LiftedMark(string Before, char Mark);

    private static bool IsUpperVowel(char c) => c is '\u0E31' or (>= '\u0E34' and <= '\u0E37') or '\u0E47' or '\u0E4D';

    private static bool IsToneMark(char c) => c is >= '\u0E48' and <= '\u0E4B';

    public static (string Stripped, List<LiftedMark> Marks) SplitStackedMarks(string s)
    {
        var stripped = new StringBuilder(s.Length);
        var marks = new List<LiftedMark>();
        var previous = '\0';
        foreach (var c in s)
        {
            if (IsToneMark(c) && IsUpperVowel(previous))
                marks.Add(new LiftedMark(stripped.ToString(), c));
            else
                stripped.Append(c);
            previous = c;
        }
        return (stripped.ToString(), marks);
    }
}
