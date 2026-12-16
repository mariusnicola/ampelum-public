using System.Globalization;
using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.Orchestration;

// What a condition tells about itself when asked: each comparison it made and what each side read.
internal sealed partial class ConditionParser
{
    // A path inside a side: its text, how to read it, and its root when it is one bare word.
    sealed record PathRef(string Text, Func<ConditionFrame, JsonNode?> Eval, string? Bare);

    // One side of a comparison. Word is set for one bare word, Literal for one number, text or true or false.
    sealed record Side(string Text, Func<ConditionFrame, JsonNode?> Eval, string? Word, bool Literal, IReadOnlyList<PathRef> Paths);

    string SpanFrom(int start) => _text[start.._tokens[_pos - 1].End];

    Side Operand(Func<Func<ConditionFrame, JsonNode?>> parse)
    {
        var from = _pos;
        var known = _paths.Count;
        var eval = parse();
        var first = _tokens[from];
        var single = _pos - from == 1;
        var literal = single && (first.IsString || IsLiteralWord(first.Text));
        return new Side(SpanFrom(first.Start), eval, single && !literal ? first.Text : null, literal, _paths.GetRange(known, _paths.Count - known));
    }

    static bool Told(ConditionFrame frame, string text, bool holds, params Side[] sides)
    {
        frame.Trace?.Add(new WorkflowComparison(text, [.. sides.SelectMany(side => ReadBy(frame, side))], holds));
        return holds;
    }

    static bool ToldAge(ConditionFrame frame, string text, Side side, bool holds)
    {
        if (frame.Trace is null) return holds;
        var now = JsonValue.Create(frame.Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        frame.Trace.Add(new WorkflowComparison(text, [.. ReadBy(frame, side), new WorkflowRead("now", now)], holds));
        return holds;
    }

    // 'not' gives one entry: the text with the 'not' and the negated answer, over what its test read.
    static bool Negated(ConditionFrame frame, string text, Func<ConditionFrame, bool> inner)
    {
        var outer = frame.Trace;
        var own = outer is null ? null : new List<WorkflowComparison>();
        frame.Trace = own;
        bool holds;
        try
        {
            holds = inner(frame);
        }
        finally
        {
            frame.Trace = outer;
        }
        outer?.Add(new WorkflowComparison(text, own is { Count: > 0 } ? own[^1].Read : [], !holds));
        return !holds;
    }

    // A side that is one literal, or one word that names nothing, reads nothing. Any other side is listed with its value,
    // then each path inside it whose text differs; values are copies.
    static IEnumerable<WorkflowRead> ReadBy(ConditionFrame frame, Side side)
    {
        if (side.Literal || (side.Word is { } word && !frame.Values.ContainsKey(word))) yield break;
        yield return new WorkflowRead(side.Text, side.Eval(frame)?.DeepClone());
        foreach (var path in side.Paths)
        {
            if (path.Text == side.Text || (path.Bare is { } root && !frame.Values.ContainsKey(root))) continue;
            yield return new WorkflowRead(path.Text, path.Eval(frame)?.DeepClone());
        }
    }
}
