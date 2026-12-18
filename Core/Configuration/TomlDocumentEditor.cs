using System.Collections;
using System.Globalization;
using System.Text;
using Tomlyn;
using Tomlyn.Helpers;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace ShiroBot.Configuration;

internal enum TomlChangeKind { Set, Replace, Remove }

internal readonly record struct TomlChange(string KeyPath, object? Value, TomlChangeKind Kind = TomlChangeKind.Set);

/// <summary>Edits TOML source without owning its file, serializer settings or configuration model.</summary>
internal static class TomlDocumentEditor
{
    // Only annotate root assignments. Lines inside a multiline string can also look like keys or table headers.
    public static string AddRootComments(string toml, IReadOnlyDictionary<string, List<string>> comments)
    {
        var document = SyntaxParser.ParseStrict(toml);
        foreach (var item in document.KeyValues)
        {
            if (item.Key is not { DotKeys.ChildrenCount: 0 } key ||
                !comments.TryGetValue(Segments(key).First(), out var lines)) continue;

            var trivia = item.LeadingTrivia ??= [];
            foreach (var line in lines)
            {
                trivia.Add(new SyntaxTrivia(TokenKind.Comment, line));
                trivia.Add(new SyntaxTrivia(TokenKind.NewLine, item.EndOfLineToken?.Text ?? Environment.NewLine));
            }
        }

        return document.ToString();
    }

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

    internal static string[] ReadPath(string keyPath)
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
                SamePath(table.Name!, newTable.Name!));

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
                if (isRoot && original.Tables.Any(table =>
                        SamePath(table.Name!, newItem.Key!)))
                    // Empty collection defaults serialize as `providers = []`, but existing
                    // configs may represent the same property with [[providers]] tables.
                    // Keep the user's table representation and never emit both TOML forms.
                    continue;

                var oldItem = oldItems.FirstOrDefault(item => SamePath(item.Key!, newItem.Key!));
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
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var document = SyntaxParser.ParseStrict(current);
        var removals = new List<(int Start, int End)>();

        RemoveItems(document.KeyValues, []);
        var tableRanges = new List<(int Start, int End)>();
        foreach (var table in document.Tables)
        {
            var tablePath = Segments(table.Name!).ToArray();
            if (!HasPrefix(tablePath, pathParts))
            {
                if (table is TableSyntax) RemoveItems(table.Items, tablePath);
                continue;
            }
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

        void RemoveItems(SyntaxList<KeyValueSyntax> items, string[] tablePath)
        {
            foreach (var item in items)
            {
                // A quoted segment containing a dot is one key, whereas a dotted key has several segments.
                var itemPath = tablePath.Concat(Segments(item.Key!)).ToArray();
                if (!HasPrefix(itemPath, pathParts)) continue;
                var end = item.EndOfLineToken is { } eol
                    ? eol.Span.Offset + eol.Span.Length
                    : item.Span.Offset + item.Span.Length;
                removals.Add((item.Span.Offset, end));
            }
        }
    }

    private static bool SamePath(KeySyntax left, KeySyntax right) =>
        Segments(left).SequenceEqual(Segments(right), StringComparer.OrdinalIgnoreCase);

    private static bool HasPrefix(string[] path, string[] prefix) =>
        path.Length >= prefix.Length && prefix.SequenceEqual(path.Take(prefix.Length), StringComparer.OrdinalIgnoreCase);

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

    internal static string FormatTomlKey(string key) => new KeySyntax(key).ToString();

    private static string FormatTomlValue(object? value)
    {
        return value switch
        {
            bool boolean => TomlFormatHelper.ToString(boolean),
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value,
                CultureInfo.InvariantCulture)!,
            // Preserve the existing spelling of positive infinity (Tomlyn emits "+inf").
            float.PositiveInfinity or double.PositiveInfinity => "inf",
            float or double or decimal =>
                TomlFormatHelper.ToString(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            TomlDateTime date => date.ToString(),
            IDictionary table => "{ " + string.Join(", ", table.Keys.Cast<object>().Select(key =>
                                     $"{FormatTomlKey(Convert.ToString(key, CultureInfo.InvariantCulture)!)} = {FormatTomlValue(table[key])}")) +
                                 " }",
            string[] strings when !strings.Contains(null) => new ArraySyntax(strings).ToString(),
            IEnumerable items and not string =>
                "[" + string.Join(", ", items.Cast<object?>().Select(FormatTomlValue)) + "]",
            _ => TomlFormatHelper.ToString(value?.ToString() ?? string.Empty, TomlPropertyDisplayKind.Default)
        };
    }

    private sealed record SpanEdit(int Offset, int Length, string Text, int Order);
}
