namespace Maki.Core.Images;

/// <summary>A line of text read off a page and the box around it, in pixels of that page.</summary>
public readonly record struct TextLine(string Text, double Left, double Top, double Right, double Bottom)
{
    public double Height => Bottom - Top;
    public double CentreX => (Left + Right) / 2;
    public double CentreY => (Top + Bottom) / 2;
}
