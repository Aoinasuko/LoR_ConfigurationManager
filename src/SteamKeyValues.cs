using System.IO;
using System.Text;

namespace RuinaProfiles;

// Steam uses the same text KeyValues format for library folders, app manifests, and Workshop metadata.
internal static class SteamKeyValues
{
    internal sealed class Node
    {
        internal Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Node? Child(string key) => Children.GetValueOrDefault(key);
        internal string? Value(string key) => Values.GetValueOrDefault(key);
    }

    internal static Node ReadFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new Parser(reader.ReadToEnd()).ReadNode(0);
    }

    private sealed class Parser(string input)
    {
        private int position;

        internal Node ReadNode(int depth)
        {
            if (depth > 64) throw Invalid();
            var node = new Node();
            while (SkipSpace())
            {
                if (input[position] == '}')
                {
                    if (depth == 0) throw Invalid();
                    position++;
                    return node;
                }

                var key = ReadText();
                if (!SkipSpace()) throw Invalid();
                if (input[position] == '{')
                {
                    position++;
                    node.Children[key] = ReadNode(depth + 1);
                }
                else
                {
                    node.Values[key] = ReadText();
                }
            }
            return depth == 0 ? node : throw Invalid();
        }

        private bool SkipSpace()
        {
            while (position < input.Length)
            {
                if (char.IsWhiteSpace(input[position])) position++;
                else if (input.AsSpan(position).StartsWith("//"))
                {
                    while (position < input.Length && input[position] != '\n') position++;
                }
                else return true;
            }
            return false;
        }

        private string ReadText()
        {
            if (input[position] == '"')
            {
                position++;
                var value = new StringBuilder();
                while (position < input.Length)
                {
                    char c = input[position++];
                    if (c == '"') return value.ToString();
                    if (c == '\\' && position < input.Length && input[position] is '\\' or '"')
                        c = input[position++];
                    value.Append(c);
                }
                throw Invalid();
            }
            int start = position;
            while (position < input.Length && !char.IsWhiteSpace(input[position]) && input[position] is not ('{' or '}' or '"'))
                position++;
            return position == start ? throw Invalid() : input[start..position];
        }

        private static InvalidDataException Invalid() => new("Steam の設定ファイルを読み取れませんでした。");
    }
}
