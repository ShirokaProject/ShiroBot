using System.Collections;
using System.Globalization;
using System.Text;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace ShiroBot.Configuration;

internal enum TomlChangeKind { Set, Replace, Remove }

internal readonly record struct TomlChange(string KeyPath, object? Value, TomlChangeKind Kind = TomlChangeKind.Set);

/// <summary>Edits TOML source without owning its file, serializer settings or configuration model.</summary>
internal static class TomlDocumentEditor
{
    public static string Apply(string current, IEnumerable<TomlChange> changes)
    {
        DocumentSyntax? document = null;
        foreach (var (keyPath, value, kind) in changes)
        {
            var parts = ReadPath(keyPath);
            if (kind == TomlChangeKind.Set)
            {
                var literal = FormatTomlValue(value);
                if (value is not IEnumerable or string)
                {
                    document ??= SyntaxParser.ParseStrict(current);
                    if (TrySetScalar(document, parts, literal)) continue;
                }

                // Additions and collections still need the merge rules for section placement and table arrays.
                current = MergeToml(Flush(), MakePatch(parts, literal), true);
            }
            else
            {
                current = Replace(Flush(), parts, value, kind == TomlChangeKind.Remove);
            }
        }

        var result = Flush();
        SyntaxParser.ParseStrict(result);
        return result;

        // Consecutive scalar edits share the AST. Span edits must start with freshly rendered text.
        string Flush()
        {
            if (document is null) return current;
            var text = document.ToString();
            document = null;
            return text;
        }
    }

    private static string[] ReadPath(string keyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);
        if (keyPath.Contains('"') || keyPath.Contains('\''))
        {
            var parsed = SyntaxParser.ParseStrict($"{keyPath} = 0");
            if (parsed.KeyValues.ChildrenCount != 1 || parsed.Tables.ChildrenCount != 0)
                throw new ArgumentException("无效的配置键路径。", nameof(keyPath));
            return [.. Segments(parsed.KeyValues.GetChild(0)!.Key!)];
        }

        var parts = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? parts : throw new ArgumentException("配置键路径不能为空。", nameof(keyPath));
    }

    private static IEnumerable<string> Segments(KeySyntax key)
    {
        yield return Name(key.Key!);
        foreach (var part in key.DotKeys) yield return Name(part.Key!);

        static string Name(BareKeyOrStringValueSyntax part) => part switch
        {
            BareKeySyntax bare => bare.Key!.Text!,
            StringValueSyntax quoted => quoted.Value!,
            _ => throw new InvalidOperationException("不支持的 TOML 键。")
        };
    }

    private static bool TrySetScalar(DocumentSyntax document, string[] path, string literal)
    {
        KeyValueSyntax? match = null;
        foreach (var item in document.KeyValues)
        {
            if (!Segments(item.Key!).SequenceEqual(path, StringComparer.OrdinalIgnoreCase)) continue;
            if (match is not null) return false;
            match = item;
        }

        foreach (var table in document.Tables.OfType<TableSyntax>())
        {
            var prefix = Segments(table.Name!).ToArray();
            if (prefix.Length >= path.Length ||
                !prefix.SequenceEqual(path.Take(prefix.Length), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var item in table.Items)
            {
                if (!Segments(item.Key!).SequenceEqual(path.Skip(prefix.Length), StringComparer.OrdinalIgnoreCase))
                    continue;
                if (match is not null) return false;
                match = item;
            }
        }

        if (match?.Value is not { ChildrenCount: 1 } previous || previous.GetChild(0) is not SyntaxToken oldToken)
            return false;
        var fragment = SyntaxParser.ParseStrict("v=" + literal).KeyValues.GetChild(0)!;
        var next = fragment.Value!;
        if (next.ChildrenCount != 1 || next.GetChild(0) is not SyntaxToken token) return false;

        // Tomlyn can attach whitespace and the inline comment to the scalar's token, not just to the node.
        next.LeadingTrivia = previous.LeadingTrivia;
        next.TrailingTrivia = previous.TrailingTrivia;
        token.LeadingTrivia = oldToken.LeadingTrivia;
        token.TrailingTrivia = oldToken.TrailingTrivia;
        fragment.Value = null; // Tomlyn nodes can have only one parent.
        match.Value = next;
        return true;
    }

    private static string MakePatch(string[] parts, string literal)
    {
        var header = parts.Length == 1 ? string.Empty : $"[{string.Join('.', parts[..^1].Select(FormatTomlKey))}]\n";
        return $"{header}{FormatTomlKey(parts[^1])} = {literal}\n";
    }

    internal static string MergeToml(string current, string incoming, bool overwriteExisting)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            SyntaxParser.ParseStrict(incoming);
            return incoming;
        }

        var original = SyntaxParser.ParseStrict(current);
        var replacement = SyntaxParser.ParseStrict(incoming);
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var edits = new List<SpanEdit>();
        var matchedTables = new HashSet<TableSyntaxBase>();
        MergeSection(original.KeyValues, replacement.KeyValues, original.Tables.ChildrenCount > 0
                ? original.Tables.GetChild(0)!.Span.Offset
                : current.Length,
            true);

        foreach (var newTable in replacement.Tables)
        {
            var oldTable = original.Tables.FirstOrDefault(table =>
                !matchedTables.Contains(table) &&
                table.GetType() == newTable.GetType() &&
                string.Equals(table.Name!.ToString().Trim(), newTable.Name!.ToString().Trim(),
                    StringComparison.OrdinalIgnoreCase));

            if (oldTable is null)
            {
                var sectionText = newTable.ToString().TrimStart('\r', '\n');
                var separator = current.Length == 0 || current.EndsWith("\n\n", StringComparison.Ordinal)
                    ? string.Empty
                    : current.EndsWith('\n')
                        ? newline
                        : newline + newline;
                edits.Add(new SpanEdit(current.Length, 0, separator + ConvertNewlines(sectionText, newline),
                    edits.Count));
                continue;
            }

            matchedTables.Add(oldTable);
            var insertion = oldTable.Items.ChildrenCount > 0
                ? EndOfLine(oldTable.Items.GetChild(oldTable.Items.ChildrenCount - 1)!)
                : EndOfTableHeader(oldTable);
            MergeSection(oldTable.Items, newTable.Items, insertion, false);
        }

        if (edits.Count == 0) return current;

        // Apply source-span edits from the end, so earlier offsets remain valid.
        var updated = edits.OrderByDescending(edit => edit.Offset).ThenByDescending(edit => edit.Order)
            .Aggregate(current, (text, edit) => text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text));

        SyntaxParser.ParseStrict(updated);
        return updated;

        void MergeSection(SyntaxList<KeyValueSyntax> oldItems, SyntaxList<KeyValueSyntax> newItems, int insertion,
            bool isRoot)
        {
            var additions = new StringBuilder();
            foreach (var newItem in newItems)
            {
                var key = newItem.Key!.ToString().Trim();
                if (isRoot && original.Tables.Any(table =>
                        string.Equals(table.Name!.ToString().Trim(), key, StringComparison.OrdinalIgnoreCase)))
                    // Empty collection defaults serialize as `providers = []`, but existing
                    // configs may represent the same property with [[providers]] tables.
                    // Keep the user's table representation and never emit both TOML forms.
                    continue;

                var oldItem = oldItems.FirstOrDefault(item =>
                    string.Equals(item.Key!.ToString().Trim(), key, StringComparison.OrdinalIgnoreCase));
                if (oldItem is null)
                {
                    additions.Append(ConvertNewlines(newItem.ToString(), newline));
                }
                else if (overwriteExisting)
                {
                    var oldValue = oldItem.Value!.Span;
                    var newValue = newItem.Value!.Span;
                    var literal = incoming.Substring(newValue.Offset, newValue.Length);
                    if (current.AsSpan(oldValue.Offset, oldValue.Length).SequenceEqual(literal)) continue;
                    edits.Add(new SpanEdit(oldValue.Offset, oldValue.Length, ConvertNewlines(literal, newline),
                        edits.Count));
                }
            }

            if (additions.Length <= 0) return;
            var prefix = insertion > 0 && current[insertion - 1] != '\n' ? newline : string.Empty;
            // Existing-section fields must precede any new tables appended at the same offset.
            edits.Add(new SpanEdit(insertion, 0, prefix + additions, -1));
        }

        int EndOfLine(KeyValueSyntax item)
        {
            return item.EndOfLineToken is { } eol
                ? eol.Span.Offset + eol.Span.Length
                : item.Span.Offset + item.Span.Length;
        }

        int EndOfTableHeader(TableSyntaxBase table)
        {
            return table.EndOfLineToken is { } eol
                ? eol.Span.Offset + eol.Span.Length
                : table.CloseBracket!.Span.Offset + table.CloseBracket.Span.Length;
        }
    }

    private static string ConvertNewlines(string text, string newline)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
    }

    private static string Replace(string current, string[] pathParts, object? value, bool remove)
    {
        var fullName = string.Join('.', pathParts.Select(FormatTomlKey));
        var parentName = string.Join('.', pathParts[..^1].Select(FormatTomlKey));
        var leaf = pathParts[^1];
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var document = SyntaxParser.ParseStrict(current);
        var removals = new List<(int Start, int End)>();

        var parentItems = parentName.Length == 0
            ? document.KeyValues
            : document.Tables.OfType<TableSyntax>()
                .FirstOrDefault(table => SameTomlName(table.Name!.ToString(), parentName))?.Items;
        if (parentItems is not null)
            // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
            // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
            foreach (var item in parentItems)
            {
                if (!SameTomlName(item.Key!.ToString(), leaf)) continue;
                var end = item.EndOfLineToken is { } eol
                    ? eol.Span.Offset + eol.Span.Length
                    : item.Span.Offset + item.Span.Length;
                removals.Add((item.Span.Offset, end));
            }

        var tables = document.Tables.ToList();
        var tableRanges = new List<(int Start, int End)>();
        // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var table in tables)
        {
            var name = table.Name!.ToString().Trim();
            if (!SameTomlName(name, fullName) &&
                !name.StartsWith(fullName + ".", StringComparison.OrdinalIgnoreCase)) continue;
            // Stop at the table's last key: comments and blank lines after it introduce what follows.
            var end = table.Items.ChildrenCount > 0
                ? table.Items.GetChild(table.Items.ChildrenCount - 1) is { EndOfLineToken: { } eol }
                    ? eol.Span.Offset + eol.Span.Length
                    : table.Items.GetChild(table.Items.ChildrenCount - 1)!.Span.Offset +
                      table.Items.GetChild(table.Items.ChildrenCount - 1)!.Span.Length
                : table.EndOfLineToken is { } headerEol
                    ? headerEol.Span.Offset + headerEol.Span.Length
                    : table.CloseBracket!.Span.Offset + table.CloseBracket.Span.Length;
            tableRanges.Add((table.Span.Offset, end));
        }

        // Blank lines separating the removed tables from each other go with them, so rewriting a list
        // does not leave a growing gap behind.
        var firstRemovedTable = tableRanges.Count == 0 ? (int?)null : tableRanges.Min(range => range.Start);
        foreach (var (start, end) in tableRanges)
        {
            var extendedStart = start;
            if (start != firstRemovedTable)
            {
                var scan = start;
                while (scan > 0 && current[scan - 1] is ' ' or '\t' or '\r' or '\n') scan--;
                var lineEnd = current.IndexOf('\n', scan);
                if (lineEnd >= 0 && lineEnd < start) extendedStart = lineEnd + 1;
            }

            removals.Add((extendedStart, end));
        }

        var updated = current;
        foreach (var (start, end) in removals.OrderByDescending(range => range.Start))
            updated = updated.Remove(start, end - start);

        if (remove) return updated;

        var block = value switch
        {
            IDictionary tableValue => $"[{fullName}]{newline}{FormatTomlTableBody(tableValue, newline, fullName)}",
            IList { Count: > 0 } list when list.Cast<object?>().All(item => item is IDictionary) =>
                string.Concat(list.Cast<IDictionary>().Select(element =>
                    $"[[{fullName}]]{newline}{FormatTomlTableBody(element, newline, fullName)}{newline}")),
            _ => null
        };

        if (block is null) return MergeToml(updated, MakePatch(pathParts, FormatTomlValue(value)), true);

        // Blocks go where the old tables were, else at the end; a table must not precede root keys it could capture.
        var shift = removals.Where(range => firstRemovedTable is { } first && range.Start < first)
            .Sum(range => range.End - range.Start);
        var insertAt = firstRemovedTable is { } offset ? offset - shift : updated.Length;
        var beforeBlock = updated.AsSpan(0, insertAt);
        // Count complete line endings so CRLF's '\r' is not mistaken for a nonblank line.
        var prefix = insertAt == 0 || beforeBlock.EndsWith(newline + newline, StringComparison.Ordinal)
            ? string.Empty
            : beforeBlock.EndsWith(newline, StringComparison.Ordinal)
                ? newline
                : newline + newline;
        // Keep exactly one blank line after the block: reuse the one already there.
        var suffix = insertAt < updated.Length && updated[insertAt] is not ('\n' or '\r') ? newline : string.Empty;
        updated = updated.Insert(insertAt, prefix + block.TrimEnd('\r', '\n') + newline + suffix);
        return updated;
    }

    private static bool SameTomlName(string left, string right)
    {
        return string.Equals(
            string.Join('.', left.Split('.', StringSplitOptions.TrimEntries).Select(part => part.Trim('"'))),
            string.Join('.', right.Split('.', StringSplitOptions.TrimEntries).Select(part => part.Trim('"'))),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Plain keys first, then nested tables as their own <c>[path.key]</c> sections and arrays of tables as
    ///     <c>[[path.key]]</c>, recursively, so nested config stays one key per line instead of a long inline table.
    /// </summary>
    private static string FormatTomlTableBody(IDictionary table, string newline, string path)
    {
        var body = new StringBuilder();
        var sections = new StringBuilder();
        foreach (var key in table.Keys.Cast<object>())
        {
            var name = FormatTomlKey(Convert.ToString(key, CultureInfo.InvariantCulture)!);
            var value = table[key];
            var child = $"{path}.{name}";
            switch (value)
            {
                case IDictionary nested:
                    sections.Append(newline).Append($"[{child}]{newline}")
                        .Append(FormatTomlTableBody(nested, newline, child));
                    break;
                case IList { Count: > 0 } list when list.Cast<object?>().All(item => item is IDictionary):
                    foreach (var element in list.Cast<IDictionary>())
                        sections.Append(newline).Append($"[[{child}]]{newline}")
                            .Append(FormatTomlTableBody(element, newline, child));
                    break;
                default:
                    body.Append($"{name} = {FormatTomlValue(value)}{newline}");
                    break;
            }
        }

        return body.Append(sections).ToString();
    }

    private static string FormatTomlKey(string key)
    {
        return key.Length > 0 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            ? key
            : QuoteTomlString(key);
    }

    private static string FormatTomlValue(object? value)
    {
        return value switch
        {
            null => "\"\"",
            string text => QuoteTomlString(text),
            bool boolean => boolean ? "true" : "false",
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value,
                CultureInfo.InvariantCulture)!,
            float or double or decimal => FormatTomlFloat(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            Enum enumValue => QuoteTomlString(enumValue.ToString()),
            TomlDateTime date => date.ToString(),
            IDictionary table => "{ " + string.Join(", ", table.Keys.Cast<object>().Select(key =>
                                     $"{FormatTomlKey(Convert.ToString(key, CultureInfo.InvariantCulture)!)} = {FormatTomlValue(table[key])}")) +
                                 " }",
            IEnumerable items and not string => FormatTomlArray(items),
            _ => QuoteTomlString(value.ToString() ?? string.Empty)
        };
    }

    // A whole number written as "1" would turn a float setting into an integer on the next load.
    private static string FormatTomlFloat(double value)
    {
        return double.IsNaN(value) ? "nan"
            : double.IsPositiveInfinity(value) ? "inf"
            : double.IsNegativeInfinity(value) ? "-inf"
            : value.ToString("R", CultureInfo.InvariantCulture) is var text &&
              text.IndexOfAny(['.', 'E', 'e']) < 0 ? text + ".0"
            : value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string FormatTomlArray(IEnumerable items)
    {
        var values = items.Cast<object?>().Select(FormatTomlValue);
        return "[" + string.Join(", ", values) + "]";
    }

    // TOML basic string: escape only quotes, backslashes and control characters. Non-ASCII text such as
    // Chinese names is written as-is (JSON serialization escaped it to \uXXXX).
    private static string QuoteTomlString(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
            switch (ch)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append(@"\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (char.IsControl(ch))
                        builder.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                    else builder.Append(ch);
                    break;
            }

        return builder.Append('"').ToString();
    }

    private sealed record SpanEdit(int Offset, int Length, string Text, int Order);
}
