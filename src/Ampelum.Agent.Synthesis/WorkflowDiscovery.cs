namespace SignalGrid.Ampelum.Agent.Synthesis;

/// <summary>Gap: a document leaves something open. Contradiction: two documents say different things.</summary>
public enum OpenPointKind { Gap, Contradiction }

/// <summary>A named text the model reads, for example "sop.md" or "api". The name is unique in a request.</summary>
public sealed record SourceDocument(string Name, string Text);

/// <summary>
/// Where a point comes from. The model names a quote; a point the library returns carries the whole sentence
/// that quote lies in (list marker removed, text as written in the document).
/// </summary>
public sealed record SourcePlace(string Document, string Quote);

/// <summary>One thing the documents leave open. The library makes the id from the places, never the model.</summary>
public sealed record OpenPoint(string Id, OpenPointKind Kind, IReadOnlyList<SourcePlace> Places, string? StepId, string Question);

/// <summary>
/// A person's reply to one point. HumanDecides means no rule is given: the workflow gets an escalate step
/// whose reason is the point's question.
/// </summary>
public sealed record PointAnswer(OpenPoint Point, string Text, bool HumanDecides = false);

/// <summary>A point as the model writes it, before the checks widen its places to sentences and set the id.</summary>
public sealed record OpenPointDraft(OpenPointKind Kind, SourcePlace[] Places, string? StepId, string Question);

/// <summary>
/// Why a point or a reply was not accepted. AlreadyAnswered is reported, never retried; the others are retry kinds.
/// </summary>
public enum DiscoveryProblemKind
{
    InvalidYaml, AskedAfterAnswers, NumberNotInSources, EscalateMissing,
    BadPoint, QuoteNotFound, QuoteNotUnique, QuoteTooBroad,
    ContradictionNeedsTwoDocuments, AlreadyAnswered,
}

public sealed record DiscoveryProblem(DiscoveryProblemKind Kind, string Detail);

/// <summary>A draft that was not kept, with the reason.</summary>
public sealed record DroppedPoint(OpenPointDraft Draft, DiscoveryProblem Why);

/// <summary>MaxSentenceChars is the longest sentence a quote may point at. Normalize rewrites the model's YAML before it is checked.</summary>
public sealed record DiscoveryOptions(int MaxAttempts = 3, int MaxSentenceChars = 400, Func<string, string>? Normalize = null);

/// <summary>
/// What to build from. The tool listing is a document like the others. Conventions are the caller's YAML rules.
/// Answers whose sentence no document contains any more are ignored everywhere. AskNewPoints false means the
/// model may ask nothing new (the second pass, after a person answered).
/// </summary>
public sealed record DiscoveryRequest(
    IReadOnlyList<SourceDocument> Documents, string Conventions,
    IReadOnlyList<PointAnswer>? Answers = null, bool AskNewPoints = true);

/// <summary>Ready: a validated workflow and nothing open. NeedsAnswers: the draft and every open point. Failed: no usable reply.</summary>
public enum DiscoveryOutcome { Ready, NeedsAnswers, Failed }

/// <summary>Which workflow steps carry one numbered step of the procedure.</summary>
public sealed record StepTrace(string Step, IReadOnlyList<string> StepIds);

/// <summary>
/// The result of one discovery pass. Dropped: points the model gave that were not kept, each with its reason.
/// ModelCalls is the real number of calls the chat client saw.
/// </summary>
public sealed record DiscoveryResult(
    DiscoveryOutcome Outcome, string? Yaml, IReadOnlyList<OpenPoint> OpenPoints,
    IReadOnlyList<StepTrace> Trace, IReadOnlyList<DiscoveryProblem> Problems,
    IReadOnlyList<DroppedPoint> Dropped, int ModelCalls);

public interface IWorkflowDiscovery
{
    /// <summary>One discovery pass: at most MaxAttempts model calls when no retry hook is set. Never writes a file.</summary>
    /// <exception cref="ArgumentException">No documents, or a blank or repeated document name.</exception>
    Task<DiscoveryResult> DiscoverAsync(DiscoveryRequest request, CancellationToken ct = default);
}
