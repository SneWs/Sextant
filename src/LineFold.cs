namespace Sextant;

/// <summary>
/// Splits one logical line into rows the diff list can virtualize.
/// A normal line stays whole and the diff scrolls sideways.
/// One text layout of a few hundred thousand characters stalls the window, so only a line
/// past <see cref="EditorColumns"/> is split.
/// </summary>
public static class LineFold
{
    public const int Columns = 256;

    /// <summary>Past this length a diff editor line is split. Shorter lines scroll horizontally.</summary>
    public const int EditorColumns = 16384;

    public static int Count(string text, int columns = Columns)
    {
        if (columns < 1)
            columns = 1;
        if (text.Length == 0)
            return 1;
        return (text.Length + columns - 1) / columns;
    }

    /// <summary>
    /// The text for one row, or null when this row is only padding for the other column.
    /// </summary>
    public static string? Piece(string text, int index, int columns = Columns)
    {
        if (columns < 1)
            columns = 1;
        if (index < 0)
            return null;
        if (text.Length == 0)
            return index == 0 ? "" : null;
        var start = index * columns;
        if ((uint)start >= (uint)text.Length)
            return null;
        var length = Math.Min(columns, text.Length - start);
        return text.Substring(start, length);
    }

    /// <summary>Pieces placed in the diff editor. One piece when the line scrolls instead of wrapping.</summary>
    public static IReadOnlyList<string> EditorPieces(string text)
    {
        var count = Count(text, EditorColumns);
        if (count == 1)
            return [text];
        var pieces = new string[count];
        for (var index = 0; index < count; index++)
            pieces[index] = Piece(text, index, EditorColumns) ?? "";
        return pieces;
    }
}
