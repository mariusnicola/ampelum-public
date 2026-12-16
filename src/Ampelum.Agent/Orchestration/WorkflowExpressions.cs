using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.Orchestration;

/// <summary>One value a comparison read, as written; a null value means not set.</summary>
/// <param name="Text">The path or calculation as written.</param>
/// <param name="Value">A copy of what it read; null when there was none.</param>
public sealed record WorkflowRead(string Text, JsonNode? Value);

/// <summary>One comparison an evaluation made: its text, what it read and whether it held.</summary>
/// <param name="Text">The comparison as written.</param>
/// <param name="Read">Each side that read something, then each path inside a calculation.</param>
/// <param name="Holds">The answer of this comparison.</param>
public sealed record WorkflowComparison(string Text, IReadOnlyList<WorkflowRead> Read, bool Holds);

/// <summary>One comparison as written.</summary>
/// <param name="Left">The left side.</param>
/// <param name="Op">One of == != &lt; &lt;= &gt; &gt;=, <c>exists</c>, <c>now</c> for an age test, or empty for a bare value.</param>
/// <param name="Right">The right side; empty when there is none.</param>
public sealed record WorkflowTerm(string Left, string Op, string Right);

/// <summary>Expression text that cannot be read. <see cref="Exception.Message"/> says where and what to write instead.</summary>
public sealed class WorkflowExpressionException : FormatException
{
    internal WorkflowExpressionException(string text, int position, string detail)
        : base($"\"{text}\" has an error at position {position}: {detail}.")
    {
        Text = text;
        Position = position;
    }

    /// <summary>The text that could not be read.</summary>
    public string Text { get; }

    /// <summary>The 0-based offset of the bad token in <see cref="Text"/>.</summary>
    public int Position { get; }
}

/// <summary>A parsed condition of the workflow grammar (see <see cref="WorkflowConditions"/>); immutable and safe to share.</summary>
public sealed class WorkflowCondition
{
    readonly Func<ConditionFrame, bool> _test;

    WorkflowCondition(Func<ConditionFrame, bool> test, IReadOnlyList<WorkflowTerm> terms)
    {
        _test = test;
        Terms = terms;
    }

    /// <summary>The comparisons as written, in source order, without their <c>not</c>.</summary>
    public IReadOnlyList<WorkflowTerm> Terms { get; }

    /// <summary>Reads a condition; <paramref name="names"/> are the roots a path may start with, null allows any word.</summary>
    /// <exception cref="WorkflowExpressionException">The text cannot be read.</exception>
    public static WorkflowCondition Parse(string text, IReadOnlySet<string>? names)
    {
        ArgumentNullException.ThrowIfNull(text);
        var (test, terms) = ConditionParser.ParseCondition(text, names);
        return new WorkflowCondition(test, terms);
    }

    /// <summary>True when the condition holds. Each comparison made is added to <paramref name="trace"/> when one is given.</summary>
    public bool Holds(IReadOnlyDictionary<string, JsonNode?> values, DateTimeOffset now, ICollection<WorkflowComparison>? trace = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        return _test(new ConditionFrame(values, now, trace));
    }
}

/// <summary>A parsed value: a path, a literal or arithmetic over them; immutable and safe to share.</summary>
public sealed class WorkflowValue
{
    readonly Func<ConditionFrame, JsonNode?> _eval;

    WorkflowValue(Func<ConditionFrame, JsonNode?> eval) => _eval = eval;

    /// <summary>Reads a value; <paramref name="names"/> as in <see cref="WorkflowCondition.Parse"/>.</summary>
    /// <exception cref="WorkflowExpressionException">The text cannot be read.</exception>
    public static WorkflowValue Parse(string text, IReadOnlySet<string>? names)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new WorkflowValue(ConditionParser.ParseValue(text, names));
    }

    /// <summary>
    /// The value, or null with the first path that has none. A path returns the node itself, so DeepClone it before
    /// attaching it elsewhere. <paramref name="missingPath"/> is null when every path resolves and the value is still
    /// missing, as for arithmetic on text or a division by zero.
    /// </summary>
    public JsonNode? Evaluate(IReadOnlyDictionary<string, JsonNode?> values, out string? missingPath)
    {
        ArgumentNullException.ThrowIfNull(values);
        var frame = new ConditionFrame(values, default);
        var value = _eval(frame);
        missingPath = frame.MissingPath;
        return value;
    }

    /// <summary>Equality as the <c>==</c> operator sees it; false when a side has no value.</summary>
    public static bool AreEqual(JsonNode? left, JsonNode? right) => ConditionValues.Compare(left, right) == 0;

    /// <summary>
    /// The element a path's <c>[key]</c> picks from a list, or null. A key that is an entry of <paramref name="values"/>
    /// picks the first element whose field of that name equals the entry, else the first whose id equals it; any other key
    /// matches the id.
    /// </summary>
    public static JsonNode? FindElement(JsonArray list, string key, IReadOnlyDictionary<string, JsonNode?> values)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(values);
        return ConditionValues.FindElement(list, key, values);
    }

    /// <summary>The moment an ISO 8601 text stands for (UTC when no offset is written), or null.</summary>
    public static DateTimeOffset? AsDate(JsonNode? value) => ConditionValues.AsDate(value);
}
