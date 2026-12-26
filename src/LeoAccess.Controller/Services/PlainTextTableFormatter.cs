using System.Text;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Formats tabular clipboard text as fixed-width columns. Tabs collapse to a single
/// space in Notes/Notepad, which made long names, references and emails drift under the
/// wrong heading. Padding every cell to the widest value keeps each value directly
/// under its heading even when the pasted text is proportional.
/// </summary>
public static class PlainTextTableFormatter
{
    public static string Format(
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string>> rows,
        string columnSeparator = "  ")
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        if (headers.Count == 0)
            return string.Empty;

        var cleanedRows = rows
            .Select(row => Enumerable.Range(0, headers.Count)
                .Select(index => Clean(index < row.Count ? row[index] : string.Empty))
                .ToArray())
            .ToList();

        var widths = new int[headers.Count];
        for (var column = 0; column < headers.Count; column++)
        {
            widths[column] = Clean(headers[column]).Length;
            foreach (var row in cleanedRows)
                widths[column] = Math.Max(widths[column], row[column].Length);
        }

        var builder = new StringBuilder();
        AppendLine(builder, headers.Select(Clean).ToArray(), widths, columnSeparator);
        foreach (var row in cleanedRows)
            AppendLine(builder, row, widths, columnSeparator);

        return builder.ToString();
    }

    private static void AppendLine(
        StringBuilder builder,
        IReadOnlyList<string> cells,
        IReadOnlyList<int> widths,
        string columnSeparator)
    {
        for (var column = 0; column < cells.Count; column++)
        {
            if (column > 0)
                builder.Append(columnSeparator);
            builder.Append(cells[column].PadRight(widths[column]));
        }

        // Trim the padding of the final cell only; inner spacing stays intact.
        while (builder.Length > 0 && builder[^1] == ' ')
            builder.Length--;
        builder.AppendLine();
    }

    private static string Clean(string value) =>
        (value ?? string.Empty)
            .Replace('\t', ' ')
            .Replace("\r", string.Empty)
            .Replace("\n", " ")
            .Trim();
}
