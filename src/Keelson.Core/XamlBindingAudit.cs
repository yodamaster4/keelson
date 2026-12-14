using System.Xml.Linq;

namespace Keelson;

public static class XamlBindingAudit
{
    private static readonly HashSet<(string Element, string Property)> TwoWayByDefault = new()
    {
        ("TextBox", "Text"),
        ("ComboBox", "Text"),
        ("ComboBox", "SelectedItem"),
        ("ComboBox", "SelectedValue"),
        ("ComboBox", "SelectedIndex"),
        ("ListBox", "SelectedItem"),
        ("ListBox", "SelectedValue"),
        ("ListBox", "SelectedIndex"),
        ("ListView", "SelectedItem"),
        ("ListView", "SelectedValue"),
        ("ListView", "SelectedIndex"),
        ("TabControl", "SelectedItem"),
        ("TabControl", "SelectedIndex"),
        ("CheckBox", "IsChecked"),
        ("RadioButton", "IsChecked"),
        ("ToggleButton", "IsChecked"),
        ("Slider", "Value"),
        ("ProgressBar", "Value"),
        ("ScrollBar", "Value"),
        ("Run", "Text"),
        ("PasswordBox", "Password"),
        ("DatePicker", "SelectedDate"),
        ("DatePicker", "Text")
    };

    public static IReadOnlyList<string> FindTwoWayReadOnlyBindings(string xaml, string viewModelSource)
    {
        var setters = PublicSetters(viewModelSource);
        var findings = new List<string>();
        var document = XDocument.Parse(xaml);
        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                var markup = attribute.Value;
                if (!markup.Contains("{Binding", StringComparison.Ordinal))
                    continue;
                if (markup.Contains("TemplatedParent", StringComparison.Ordinal))
                    continue;
                var path = BindingPath(markup);
                if (string.IsNullOrEmpty(path) || path == ".")
                    continue;
                var property = path.Split('.')[0];
                var twoWay = IsTwoWay(markup, TwoWayByDefault.Contains((element.Name.LocalName, attribute.Name.LocalName)));
                if (!twoWay)
                    continue;
                if (setters.TryGetValue(property, out var writable) && writable)
                    continue;
                var reason = setters.ContainsKey(property)
                    ? "has no public setter"
                    : "is not a property with a public setter on the view model";
                findings.Add($"{element.Name.LocalName}.{attribute.Name.LocalName} binds {DescribeMode(markup)} to {property}, which {reason}.");
            }
        }

        return findings;
    }

    public static IReadOnlyDictionary<string, bool> PublicSetters(string csharp)
    {
        var setters = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var index = 0; index < csharp.Length; index++)
        {
            if (!MatchWord(csharp, index, "public"))
                continue;
            var cursor = index + "public".Length;
            if (cursor >= csharp.Length || !char.IsWhiteSpace(csharp[cursor]))
                continue;
            cursor = SkipSpace(csharp, cursor);
            if (StartsWithWord(csharp, cursor, "class") || StartsWithWord(csharp, cursor, "record")
                || StartsWithWord(csharp, cursor, "interface") || StartsWithWord(csharp, cursor, "enum")
                || StartsWithWord(csharp, cursor, "struct") || StartsWithWord(csharp, cursor, "static"))
            {
                if (StartsWithWord(csharp, cursor, "static"))
                {
                    cursor = SkipSpace(csharp, cursor + "static".Length);
                }
                else
                {
                    continue;
                }
            }

            if (!TryReadType(csharp, ref cursor))
                continue;
            cursor = SkipSpace(csharp, cursor);
            if (!TryReadName(csharp, ref cursor, out var name))
                continue;
            cursor = SkipSpace(csharp, cursor);
            if (cursor >= csharp.Length)
                break;
            if (csharp[cursor] == '(')
                continue;
            if (StartsWithWord(csharp, cursor, "=>"))
            {
                setters[name] = false;
                continue;
            }

            if (csharp[cursor] != '{')
                continue;
            var body = ReadBrace(csharp, cursor);
            setters[name] = HasPublicSet(body);
            index = cursor;
        }

        return setters;
    }

    private static bool HasPublicSet(string body)
    {
        for (var index = 0; index < body.Length; index++)
        {
            if (!MatchWord(body, index, "set") && !MatchWord(body, index, "init"))
                continue;
            var word = MatchWord(body, index, "init") ? "init" : "set";
            var previous = body[..index];
            var lineStart = previous.LastIndexOf('\n');
            var line = previous[(lineStart + 1)..];
            if (line.Contains("private", StringComparison.Ordinal) || line.Contains("protected", StringComparison.Ordinal) || line.Contains("internal", StringComparison.Ordinal))
                continue;
            if (word == "init")
                return false;
            return true;
        }

        return false;
    }

    private static string DescribeMode(string markup)
    {
        if (markup.Contains("Mode=OneWayToSource", StringComparison.Ordinal))
            return "OneWayToSource";
        if (markup.Contains("Mode=TwoWay", StringComparison.Ordinal))
            return "TwoWay";
        return "TwoWay by default";
    }

    private static bool IsTwoWay(string markup, bool defaultsTwoWay)
    {
        if (markup.Contains("Mode=OneWayToSource", StringComparison.Ordinal))
            return true;
        if (markup.Contains("Mode=TwoWay", StringComparison.Ordinal))
            return true;
        if (markup.Contains("Mode=OneWay", StringComparison.Ordinal) || markup.Contains("Mode=OneTime", StringComparison.Ordinal))
            return false;
        return defaultsTwoWay;
    }

    private static string BindingPath(string markup)
    {
        var start = markup.IndexOf("{Binding", StringComparison.Ordinal);
        if (start < 0)
            return "";
        var inner = markup[(start + "{Binding".Length)..].TrimStart();
        var end = inner.IndexOf('}');
        if (end >= 0)
            inner = inner[..end];
        inner = inner.Trim();
        var comma = inner.IndexOf(',');
        var token = (comma >= 0 ? inner[..comma] : inner).Trim();
        if (token.StartsWith("Path=", StringComparison.Ordinal))
            return token["Path=".Length..].Trim();
        if (token.Contains('='))
            return "";
        return token;
    }

    private static bool TryReadType(string text, ref int cursor)
    {
        var start = cursor;
        var depth = 0;
        while (cursor < text.Length)
        {
            var character = text[cursor];
            if (character == '<')
                depth++;
            else if (character == '>')
                depth--;
            else if (depth == 0 && char.IsWhiteSpace(character))
                break;
            else if (depth == 0 && character is '(' or '{' or '=' or ';')
                return false;
            cursor++;
        }

        return cursor > start;
    }

    private static bool TryReadName(string text, ref int cursor, out string name)
    {
        var start = cursor;
        if (cursor >= text.Length || !(char.IsLetter(text[cursor]) || text[cursor] == '_'))
        {
            name = "";
            return false;
        }

        cursor++;
        while (cursor < text.Length && (char.IsLetterOrDigit(text[cursor]) || text[cursor] == '_'))
            cursor++;
        name = text[start..cursor];
        return true;
    }

    private static string ReadBrace(string text, int open)
    {
        var depth = 0;
        for (var index = open; index < text.Length; index++)
        {
            if (text[index] == '{')
                depth++;
            else if (text[index] == '}')
            {
                depth--;
                if (depth == 0)
                    return text[open..(index + 1)];
            }
        }

        return text[open..];
    }

    private static int SkipSpace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
        return index;
    }

    private static bool StartsWithWord(string text, int index, string word) => MatchWord(text, index, word);

    private static bool MatchWord(string text, int index, string word)
    {
        if (index < 0 || index + word.Length > text.Length)
            return false;
        if (!text.AsSpan(index, word.Length).Equals(word, StringComparison.Ordinal))
            return false;
        if (index > 0 && (char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_'))
            return false;
        var after = index + word.Length;
        return after >= text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_');
    }
}
