namespace Maki.Core.Parsing;

/// <summary>
/// Reads a Chinese or Japanese numeral written in characters (一, 十二, 一百零五, 两千), as file names
/// use them in "第十二话" and "全一册". Positional runs such as 一〇五 read digit by digit.
/// </summary>
public static class CjkNumeral
{
    /// <summary>Every character a numeral may use, for building patterns.</summary>
    public const string Characters = "〇零一二两兩三四五六七八九十百千";

    public static int? Parse(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 12)
        {
            return null;
        }

        if (!text.Any(c => Unit(c) is not null))
        {
            // Nine digits always fit an int.
            if (text.Length > 9)
            {
                return null;
            }

            var positional = 0;
            foreach (var c in text)
            {
                if (Digit(c) is not { } d)
                {
                    return null;
                }

                positional = positional * 10 + d;
            }

            return positional;
        }

        var total = 0;
        int? pending = null;
        var lastUnit = int.MaxValue;
        foreach (var c in text)
        {
            if (Digit(c) is { } digit)
            {
                if (pending is not null && digit != 0)
                {
                    return null;
                }

                pending = digit == 0 ? pending : digit;
                continue;
            }

            if (Unit(c) is not { } unit || unit >= lastUnit)
            {
                return null;
            }

            total += (pending ?? 1) * unit;
            pending = null;
            lastUnit = unit;
        }

        return total + (pending ?? 0);
    }

    private static int? Digit(char c) => c switch
    {
        '〇' or '零' => 0,
        '一' => 1,
        '二' or '两' or '兩' => 2,
        '三' => 3,
        '四' => 4,
        '五' => 5,
        '六' => 6,
        '七' => 7,
        '八' => 8,
        '九' => 9,
        _ => null,
    };

    private static int? Unit(char c) => c switch
    {
        '十' => 10,
        '百' => 100,
        '千' => 1000,
        _ => null,
    };
}
