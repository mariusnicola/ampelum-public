using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>
/// Turns condition or value text into a function over a <see cref="ConditionFrame"/>; the grammar is documented on
/// <see cref="WorkflowConditions"/>. Every refusal says what to write instead. Names are the roots a path may start
/// with; null allows any word.
/// </summary>
internal sealed partial class ConditionParser
{
    // A guard, not a measured limit: it keeps TimeSpan.FromDays(amount) in Age() far below the TimeSpan range, so a huge
    // number cannot overflow. A larger amount is refused as "not a duration". No test pins the edge.
    const long LongestDuration = 1_000_000;

    readonly string _text;
    readonly ConditionToken[] _tokens;
    readonly IReadOnlySet<string>? _names;
    readonly List<PathRef> _paths = [];
    readonly List<WorkflowTerm> _terms = [];
    int _pos;

    ConditionParser(string text, IReadOnlySet<string>? names)
    {
        _text = text;
        _tokens = ConditionTokenizer.Tokenize(text);
        _names = names;
    }

    ConditionToken Peek => _tokens[_pos];

    ConditionToken After => _tokens[Math.Min(_pos + 1, _tokens.Length - 1)];

    [GeneratedRegex(@"^(\d+)([dhms])$")]
    private static partial Regex Duration();

    public static (Func<ConditionFrame, bool> Test, IReadOnlyList<WorkflowTerm> Terms) ParseCondition(string text, IReadOnlySet<string>? names)
    {
        var parser = new ConditionParser(text, names);
        if (parser.Peek.IsEnd) throw parser.Error(parser.Peek, "there is no condition; write a condition such as 'step.field == value'");
        var condition = parser.Any();
        return parser.Peek.IsEnd ? (condition, parser._terms) : throw parser.Leftover();
    }

    public static Func<ConditionFrame, JsonNode?> ParseValue(string text, IReadOnlySet<string>? names)
    {
        var parser = new ConditionParser(text, names);
        if (parser.Peek.IsEnd) throw parser.Error(parser.Peek, "there is no value; write a path, a number or text in quotes");
        var value = parser.Sum();
        return parser.Peek.IsEnd
            ? value
            : throw parser.Error(parser.Peek, $"unexpected '{parser.Peek.Text}'; write one value: a path, a number, text in quotes or arithmetic");
    }

    // Both sides of 'or' and of 'and' always run, so a trace never changes the answer.
    Func<ConditionFrame, bool> Any()
    {
        var result = All();
        while (Take("or"))
        {
            var (left, right) = (result, All());
            result = frame => left(frame) | right(frame);
        }
        return result;
    }

    Func<ConditionFrame, bool> All()
    {
        var result = Test();
        while (Take("and"))
        {
            var (left, right) = (result, Test());
            result = frame => left(frame) & right(frame);
        }
        return result;
    }

    Func<ConditionFrame, bool> Test()
    {
        var start = Peek.Start;
        if (Take("not"))
        {
            var inner = Test();
            var negated = SpanFrom(start);
            return frame => Negated(frame, negated, inner);
        }

        if (Peek.Text == "now" && After.Text == "-") return Age();

        var left = Operand(Sum);
        if (Take("exists"))
        {
            if (Peek.IsComparison)
                throw Error(Peek, "'exists' is already true or false; write 'not <path> exists' or '<path> exists'");
            _terms.Add(new WorkflowTerm(left.Text, "exists", string.Empty));
            var existence = SpanFrom(start);
            return frame => Told(frame, existence, left.Eval(frame) is not null, left);
        }

        if (Peek.Text == "not") throw Error(Peek, "'not' comes first; write 'not <path> exists'");
        if (!Peek.IsComparison)
        {
            _terms.Add(new WorkflowTerm(left.Text, string.Empty, string.Empty));
            return frame => Told(frame, left.Text, ConditionValues.IsKind(left.Eval(frame), JsonValueKind.True), left);
        }

        var op = Next().Text;
        var right = Operand(() => Right(op));
        _terms.Add(new WorkflowTerm(left.Text, op, right.Text));
        var comparison = SpanFrom(start);
        return frame => Told(frame, comparison, ConditionValues.Holds(op, ConditionValues.Compare(left.Eval(frame), right.Eval(frame))), left, right);
    }

    // now - <path> <op> <duration>
    Func<ConditionFrame, bool> Age()
    {
        var start = Next().Start;
        _pos++;
        var side = Operand(Path);
        if (!Peek.IsComparison) throw Error(Peek, "a comparison is missing; write 'now - <path> <op> <duration>'");
        var op = Next().Text;
        var match = Duration().Match(Peek.Text);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var amount) || amount > LongestDuration)
            throw Error(Peek, "this is not a duration; write a duration such as 30d, 12h, 15m or 90s");
        _pos++;
        var limit = match.Groups[2].Value switch
        {
            "d" => TimeSpan.FromDays(amount),
            "h" => TimeSpan.FromHours(amount),
            "m" => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromSeconds(amount),
        };
        _terms.Add(new WorkflowTerm(side.Text, "now", string.Empty));
        var written = SpanFrom(start);
        return frame => ToldAge(frame, written, side, ConditionValues.AsDate(side.Eval(frame)) is { } date
            && ConditionValues.Holds(op, (frame.Now - date).CompareTo(limit)));
    }

    // The right side of a comparison: only here, after == or !=, may one word that is not a name stand for text.
    // With open names the word is the entry of that name when the values have one, else text, decided at run time.
    Func<ConditionFrame, JsonNode?> Right(string op)
    {
        var token = Peek;
        if (token.IsEnd) throw Error(token, $"nothing follows '{op}'; write a value after it");
        if (token.Text == "null") throw Error(token, "'null' is not a value; write 'not <path> exists' or '<path> exists'");
        var alone = token.IsWord && After.Text is not ("." or "[" or "(" or "+" or "-" or "*" or "/");
        if (!alone || _names?.Contains(token.Text) == true || IsLiteralWord(token.Text)) return Sum();
        var lower = token.Text.ToLowerInvariant();
        if (lower is "true" or "false")
            throw Error(token, $"'{token.Text}' is not a boolean; write '{lower}', or put it in quotes if it is text");
        if (op is not ("==" or "!="))
        {
            if (_names is null) return Sum();
            throw Error(token, $"'{token.Text}' is not 'trigger' or a step id; write it in quotes if it is text");
        }

        _pos++;
        var text = JsonValue.Create(token.Text);
        if (_names is not null) return _ => text;
        return frame => frame.Values.TryGetValue(token.Text, out var entry) ? entry : text;
    }

    static bool IsLiteralWord(string word) =>
        word is "true" or "false" or "now" || Duration().IsMatch(word)
        || decimal.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    Func<ConditionFrame, JsonNode?> Sum() => Chain(Product, "+", "-");

    Func<ConditionFrame, JsonNode?> Product() => Chain(Factor, "*", "/");

    Func<ConditionFrame, JsonNode?> Chain(Func<Func<ConditionFrame, JsonNode?>> item, string first, string second)
    {
        var result = item();
        while (Peek.Text == first || Peek.Text == second)
        {
            var op = Next().Text;
            var (left, right) = (result, item());
            result = frame => ConditionValues.Calculate(op, left(frame), right(frame));
        }
        return result;
    }

    Func<ConditionFrame, JsonNode?> Factor()
    {
        if (!Take("-")) return Primary();
        var inner = Primary();
        return frame => ConditionValues.AsNumber(inner(frame)) is { } number ? JsonValue.Create(-number) : null;
    }

    Func<ConditionFrame, JsonNode?> Primary()
    {
        var token = Peek;
        if (token.Text == "(") return Group();
        if (token.IsString) return Constant(JsonValue.Create(token.Text[1..^1]));
        if (!token.IsWord) throw Error(token, "a value is missing here; write a value: a path, a number or text in quotes");
        if (After.Text == "(") throw Error(token, "there are no functions; write '<list>.count' for the number of items");
        if (After.Text is not ("." or "["))
        {
            if (token.Text is "true" or "false") return Constant(JsonValue.Create(token.Text == "true"));
            if (decimal.TryParse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return Constant(JsonValue.Create(number));
        }
        return Path();
    }

    Func<ConditionFrame, JsonNode?> Group()
    {
        _pos++;
        var inner = Sum();
        if (Take(")")) return inner;
        throw Error(Peek, "parentheses group arithmetic only; write the tests without parentheses, joined by 'and' and 'or'");
    }

    Func<ConditionFrame, JsonNode?> Constant(JsonNode? value)
    {
        _pos++;
        return _ => value;
    }

    // A step id with one dot (human.check) is a name of its own: the first two words are tried as one name before the first alone.
    Func<ConditionFrame, JsonNode?> Path()
    {
        var root = Peek;
        if (root.Text == "now")
            throw Error(root, "'now' only starts a test; write 'now - <path> <op> <duration>', such as 'now - trigger.date > 30d'");
        if (Duration().IsMatch(root.Text))
            throw Error(root, "a duration stands only after 'now'; write 'now - <path> <op> <duration>'");
        var second = _tokens[Math.Min(_pos + 2, _tokens.Length - 1)];
        var joined = After.Text == "." && second.IsWord ? $"{root.Text}.{second.Text}" : null;
        if (_names is not null && !_names.Contains(root.Text) && (joined is null || !_names.Contains(joined)))
        {
            throw Error(root, $"'{root.Text}' is not 'trigger' or a step id; write 'trigger' or a step id, or put text in quotes "
                + "(a step id with more than one dot cannot be read)");
        }
        _pos++;
        var segments = new List<ConditionSegment>();
        while (Peek.Text is "." or "[") segments.Add(Next().Text == "." ? Field() : Element());
        var written = _text[root.Start..(segments.Count == 0 ? root.End : segments[^1].End)];
        var text = _text;
        Func<ConditionFrame, JsonNode?> read = frame => ReadPath(frame, text, root, joined, segments);
        _paths.Add(new PathRef(written, read, segments.Count == 0 ? root.Text : null));
        return read;
    }

    static JsonNode? ReadPath(ConditionFrame frame, string text, ConditionToken root, string? joined, List<ConditionSegment> segments)
    {
        var skip = 0;
        JsonNode? start;
        if (joined is not null && frame.Values.TryGetValue(joined, out start))
        {
            skip = 1;
        }
        else if (!frame.Values.TryGetValue(root.Text, out start))
        {
            frame.MissingPath ??= root.Text;
            return null;
        }

        var (node, failedAt) = ConditionValues.Walk(frame.Values, start, segments, skip);
        if (failedAt is { } at) frame.MissingPath ??= text[root.Start..segments[at].End];
        return node;
    }

    ConditionSegment Field()
    {
        if (!Peek.IsWord) throw Error(Peek, "a name is missing after '.'; write the field name");
        var field = Next();
        return new ConditionSegment(field.Text, null, null, field.End);
    }

    // A key of digits is an index; another word is an element id, or the entry of that name when the values have one.
    ConditionSegment Element()
    {
        const string instead = "this is not a key; write an index such as items[0] or an element id (a path cannot be a key)";
        if (!Peek.IsWord) throw Error(Peek, instead);
        var key = Next().Text;
        var close = Peek;
        if (!Take("]")) throw Error(Peek, instead);
        return int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? new ConditionSegment(null, index, null, close.End)
            : new ConditionSegment(null, null, key, close.End);
    }

    WorkflowExpressionException Leftover()
    {
        var token = Peek;
        var word = token.Text.ToLowerInvariant();
        var instead = word is "and" or "or" or "not" ? $"write '{word}' in lower case"
            : token.IsComparison ? "write two comparisons joined by 'and'"
            : "write a comparison (== != < <= > >=), 'exists', 'and' or 'or'";
        return Error(token, $"unexpected '{token.Text}'; {instead}");
    }

    ConditionToken Next() => _tokens[_pos++];

    bool Take(string text)
    {
        if (Peek.Text != text) return false;
        _pos++;
        return true;
    }

    WorkflowExpressionException Error(ConditionToken at, string detail) => new(_text, at.Start, detail);
}
