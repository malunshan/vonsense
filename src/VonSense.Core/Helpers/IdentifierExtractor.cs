namespace VonSense.Core.Helpers;

public readonly record struct IdentifierSpan(string Name, int Start, int Length);

public static class IdentifierExtractor
{
    public static IdentifierSpan? ExtractIdentifierAt(string? line, int charIndex)
    {
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        var idx = Math.Clamp(charIndex, 0, line.Length - 1);
        if (!IsIdentPart(line[idx]))
        {
            if (idx > 0 && IsIdentPart(line[idx - 1]))
            {
                idx--;
            }
            else
            {
                return null;
            }
        }

        var start = idx;
        while (start > 0 && IsIdentPart(line[start - 1]))
        {
            start--;
        }

        var end = idx + 1;
        while (end < line.Length && IsIdentPart(line[end]))
        {
            end++;
        }

        if (!IsIdentStart(line[start]))
        {
            return null;
        }

        var length = end - start;
        return new IdentifierSpan(line.Substring(start, length), start, length);
    }

    private static bool IsIdentStart(char c) =>
        (c >= 'a' && c <= 'z') ||
        (c >= 'A' && c <= 'Z') ||
        c == '_';

    private static bool IsIdentPart(char c) =>
        IsIdentStart(c) || (c >= '0' && c <= '9');
}
