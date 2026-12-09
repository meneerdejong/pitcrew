namespace PitCrewSharp.Core.Setup.Screen;

/// <summary>A word the OCR read, with where it is on the picture (pixels of the picture it read).</summary>
public sealed record ScreenWord(string Text, float X, float Y, float Width, float Height)
{
    /// <summary>
    /// How light the text of the word is, 0..255 (the brightest tenth of its pixels); -1 when not measured. AMS2 draws a
    /// setting the car does not have in grey and one it has in white (22 November 2026).
    /// </summary>
    public float Brightness { get; init; } = -1;

    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float MidY => Y + Height / 2;
}

/// <summary>A line of words the OCR read together.</summary>
public sealed record ScreenLine(IReadOnlyList<ScreenWord> Words)
{
    public string Text => string.Join(" ", Words.Select(w => w.Text));
    public float X => Words.Count == 0 ? 0 : Words.Min(w => w.X);
    public float Right => Words.Count == 0 ? 0 : Words.Max(w => w.Right);
    public float Y => Words.Count == 0 ? 0 : Words.Min(w => w.Y);
    public float MidY => Words.Count == 0 ? 0 : Words.Average(w => w.MidY);
    public float Height => Words.Count == 0 ? 0 : Words.Max(w => w.Height);

    /// <summary>
    /// A small light mark just left of the line, and just right of it: RaceRoom draws arrows (&lt; &gt;) on each side of a
    /// setting that can be changed and none beside one that cannot (22 November 2026). Null when not measured.
    /// </summary>
    public bool? LeftMark { get; init; }
    public bool? RightMark { get; init; }
}

/// <summary>What the OCR made of one picture.</summary>
public sealed record ScreenText(int Width, int Height, IReadOnlyList<ScreenLine> Lines)
{
    public override string ToString() => string.Join("\n", Lines.Select(l => $"[{l.X:0},{l.Y:0}] {l.Text}"));
}
