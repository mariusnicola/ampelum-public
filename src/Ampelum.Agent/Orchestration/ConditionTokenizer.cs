using System.Text.RegularExpressions;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>One lexical token and its offset in the source. The end of the text is the token with no text.</summary>
internal readonly record struct ConditionToken(string Text, int Start)
{
    public int End => Start + Text.Length;

    public bool IsEnd => Text.Length == 0;

    public bool IsString => Text.Length > 1 && Text[0] is '\'' or '"';

    public bool IsComparison => Text is "==" or "!=" or "<" or "<=" or ">" or ">=";

    public bool IsWord => Text.Length > 0 && (char.IsAsciiLetterOrDigit(Text[0]) || Text[0] == '_');
}

/// <summary>Splits condition text into tokens, refusing the operators other languages would accept.</summary>
internal static partial class ConditionTokenizer
{
    // The parser recurses once per bracket and per 'not', so both are limited: 100000 brackets end the process.
    // 64 is the depth the YAML reader of this library allows; 1000 is forty times the 25 tokens of the longest condition
    // the shipped sample writes.
    const int MaxNesting = 64;
    const int MaxTokens = 1000;

    // A number comes before a word, so 1e5 is a number while 30d stays a word.
    [GeneratedRegex(@"\G\s*('[^']*'|""[^""]*""|==|!=|<=|>=|<>|&&|\|\||[<>=!{}\[\]().+*/-]|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?(?![A-Za-z0-9_])|[A-Za-z0-9_]+(?:-[A-Za-z0-9_]+)*)")]
    private static partial Regex Next();

    [GeneratedRegex(@"\G\d{4}-\d{2}-\d{2}(?![A-Za-z0-9_])")]
    private static partial Regex IsoDay();

    // A number directly followed by a dash and a word character is read as a minus, so 2026-001 would be 2026 minus 1.
    [GeneratedRegex(@"\G\d+(?:\.\d+)?(?:[eE][+-]?\d+)?(?:-[A-Za-z0-9_]+)+")]
    private static partial Regex DashedNumber();

    public static ConditionToken[] Tokenize(string text)
    {
        var tokens = new List<ConditionToken>();
        var end = 0;
        var open = 0;
        for (var match = Next().Match(text); match.Success; match = match.NextMatch())
        {
            var group = match.Groups[1];
            var instead = group.Value switch
            {
                "&&" => "write 'and'",
                "||" => "write 'or'",
                "!" => "write 'not <condition>'",
                "=" => "write '=='",
                "<>" => "write '!='",
                "{" or "}" => "write the path without braces",
                _ => null,
            };
            if (instead is not null) throw new WorkflowExpressionException(text, group.Index, $"'{group.Value}' is not supported; {instead}");
            if (IsoDay().Match(text, group.Index) is { Success: true } day)
                throw new WorkflowExpressionException(text, group.Index, $"write the date in quotes, such as '{day.Value}'");
            // After a '[' the parser refuses the key with its own advice, and a quoted text is no key either.
            if ((tokens.Count == 0 || tokens[^1].Text != "[") && DashedNumber().Match(text, group.Index) is { Success: true } dashed)
            {
                throw new WorkflowExpressionException(text, group.Index,
                    $"write '{dashed.Value}' in quotes, or put spaces around the minus");
            }
            tokens.Add(new ConditionToken(group.Value, group.Index));
            end = group.Index + group.Length;
            open += group.Value switch { "(" or "[" => 1, ")" or "]" => -1, _ => 0 };
            if (open > MaxNesting || tokens.Count > MaxTokens)
            {
                throw new WorkflowExpressionException(text, group.Index,
                    $"it nests deeper than {MaxNesting} brackets or has more than {MaxTokens} words and signs; write it shorter");
            }
        }

        while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
        if (end < text.Length)
        {
            throw new WorkflowExpressionException(text, end, text[end] is '\'' or '"'
                ? "the text is not closed; write the closing quote"
                : $"unexpected character '{text[end]}'; write only names, values, comparisons, 'exists', 'not', 'and', 'or' and + - * /");
        }

        tokens.Add(new ConditionToken(string.Empty, text.Length));
        return [.. tokens];
    }
}
