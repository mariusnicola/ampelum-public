using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SignalGrid.Ampelum.Agent.Contracts;

namespace SignalGrid.Ampelum.Agent.Synthesis;

/// <summary>
/// The pure checks of document discovery: sentences, folding, ids, points, numbers, escalate steps and the answers text.
/// No model call and no I/O.
/// </summary>
public static class OpenPointChecks
{
    static readonly Regex ListMarker = new(@"^\s*(?:\d+[.)]|[-*])\s+", RegexOptions.CultureInvariant);

    // A run of digits with optional thousands commas and an optional decimal part, not glued to a letter, digit, underscore or dot.
    static readonly Regex Number = new(@"(?<![\p{L}\d_.])(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?", RegexOptions.CultureInvariant);

    static readonly Regex Percent = new(@"(?<![\p{L}\d_.])(\d+(?:\.\d+)?)\s*%", RegexOptions.CultureInvariant);

    /// <summary>
    /// Sentences of a text: split at line ends, at " | ", and after . ! ? followed by white space unless the mark follows a digit.
    /// A leading list marker (N. N) - *) is removed. Trimmed, blanks dropped. The text is returned as written.
    /// </summary>
    public static IReadOnlyList<string> Segments(string text)
    {
        var result = new List<string>();
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
            foreach (var piece in line.Split(" | "))
                AddSentences(ListMarker.Replace(piece, ""), result);
        return result;
    }

    static void AddSentences(string piece, List<string> into)
    {
        var start = 0;
        for (var i = 0; i < piece.Length - 1; i++)
        {
            if (piece[i] is not ('.' or '!' or '?') || !char.IsWhiteSpace(piece[i + 1]) || (i > 0 && char.IsDigit(piece[i - 1])))
                continue;
            AddTrimmed(piece[start..(i + 1)], into);
            start = i + 1;
        }
        AddTrimmed(piece[start..], into);
    }

    static void AddTrimmed(string sentence, List<string> into)
    {
        var trimmed = sentence.Trim();
        if (trimmed.Length > 0) into.Add(trimmed);
    }

    /// <summary>
    /// The form used to match quotes and to hash: white space (non-breaking included) collapsed to one space, lower case,
    /// curly single and double quotes folded to ' and ", en and em dashes folded to -.
    /// </summary>
    public static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        var gap = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                gap = true;
                continue;
            }
            if (gap && folded.Length > 0) folded.Append(' ');
            gap = false;
            folded.Append(c switch
            {
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' => '-',
                _ => char.ToLowerInvariant(c),
            });
        }
        return folded.ToString();
    }

    /// <summary>"p-" and the first 8 hex digits of SHA-256 over the sorted "document|Fold(sentence)" of each place.</summary>
    public static string IdOf(IEnumerable<SourcePlace> places)
    {
        var keys = places.Select(p => $"{p.Document}|{Fold(p.Quote)}").Order(StringComparer.Ordinal);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", keys)));
        return "p-" + Convert.ToHexStringLower(hash)[..8];
    }

    /// <summary>
    /// The points to keep (places widened to their sentences, ids set; drafts on one sentence merged, questions joined)
    /// and what was dropped with its reason. Never throws for a bad point.
    /// </summary>
    public static (IReadOnlyList<OpenPoint> Keep, IReadOnlyList<DroppedPoint> Dropped) CheckPoints(
        IReadOnlyList<OpenPointDraft> drafts, IReadOnlyList<SourceDocument> documents,
        IReadOnlyList<PointAnswer> answers, DiscoveryOptions options)
    {
        var keep = new List<OpenPoint>();
        var dropped = new List<DroppedPoint>();
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        var answered = PresentAnswers(answers, documents).Select(a => a.Point.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var draft in drafts)
        {
            var (places, problem) = Widen(draft, documents, options);
            if (places is null)
            {
                dropped.Add(new DroppedPoint(draft, problem!));
                continue;
            }
            var id = IdOf(places);
            if (answered.Contains(id))
            {
                dropped.Add(new DroppedPoint(draft, new DiscoveryProblem(DiscoveryProblemKind.AlreadyAnswered,
                    $"The sentence '{places[0].Quote}' is already answered.")));
            }
            else if (position.TryGetValue(id, out var at))
            {
                var first = keep[at];
                keep[at] = first with
                {
                    Kind = draft.Kind == OpenPointKind.Contradiction ? OpenPointKind.Contradiction : first.Kind,
                    StepId = first.StepId ?? draft.StepId,
                    Question = $"{first.Question} {draft.Question.Trim()}",
                };
            }
            else
            {
                position[id] = keep.Count;
                keep.Add(new OpenPoint(id, draft.Kind, places, draft.StepId, draft.Question.Trim()));
            }
        }
        return (keep, dropped);
    }

    static (IReadOnlyList<SourcePlace>? Places, DiscoveryProblem? Problem) Widen(
        OpenPointDraft draft, IReadOnlyList<SourceDocument> documents, DiscoveryOptions options)
    {
        if (draft.Places is not { Length: > 0 } || string.IsNullOrWhiteSpace(draft.Question))
            return (null, new DiscoveryProblem(DiscoveryProblemKind.BadPoint, "A point needs a place and a question."));
        foreach (var place in draft.Places)
        {
            if (place is null || string.IsNullOrWhiteSpace(place.Quote) || documents.All(d => d.Name != place.Document))
                return (null, new DiscoveryProblem(DiscoveryProblemKind.BadPoint,
                    $"A place needs a quote from a known document ('{place?.Document}')."));
        }
        // Two documents: a contradiction has a sentence in each (the contradiction rule of plan 0008, case P5), not a count that limits anything else.
        const int DocumentsForAContradiction = 2;
        if (draft.Kind == OpenPointKind.Contradiction
            && draft.Places.Select(p => p.Document).Distinct().Count() < DocumentsForAContradiction)
            return (null, new DiscoveryProblem(DiscoveryProblemKind.ContradictionNeedsTwoDocuments,
                "A contradiction needs a sentence in each of two documents."));

        var widened = new List<SourcePlace>();
        foreach (var place in draft.Places)
        {
            var (sentence, problem) = FindSentence(place, documents.First(d => d.Name == place.Document), options);
            if (sentence is null) return (null, problem);
            var found = new SourcePlace(place.Document, sentence);
            if (!widened.Contains(found)) widened.Add(found);
        }
        return (widened, null);
    }

    /// <summary>
    /// The heading line of the block where a person's answers are written at the end of a document. The block repeats words
    /// of the text above it, so a quote is searched only above this line.
    /// </summary>
    public const string AnswersHeading = "## Questions and answers";

    // The text above the last answers heading line; the whole text when there is none.
    static string AboveAnswers(string text)
    {
        var lines = text.Split('\n');
        var heading = Array.FindLastIndex(lines, line => line.TrimEnd('\r') == AnswersHeading);
        return heading < 0 ? text : string.Join('\n', lines, 0, heading);
    }

    static (string? Sentence, DiscoveryProblem? Problem) FindSentence(SourcePlace place, SourceDocument document, DiscoveryOptions options)
    {
        var sentences = Segments(AboveAnswers(document.Text));
        var quote = Fold(place.Quote);
        var matches = sentences.Where(s => Fold(s).Contains(quote, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0)
        {
            var kind = Fold(string.Join(" ", sentences)).Contains(quote, StringComparison.Ordinal)
                ? DiscoveryProblemKind.QuoteTooBroad
                : DiscoveryProblemKind.QuoteNotFound;
            return (null, new DiscoveryProblem(kind, $"The quote '{place.Quote}' is not inside one sentence of {document.Name}."));
        }
        if (matches.Count > 1)
            return (null, new DiscoveryProblem(DiscoveryProblemKind.QuoteNotUnique,
                $"The quote '{place.Quote}' lies in {matches.Count} sentences of {document.Name}."));
        if (matches[0].Length > options.MaxSentenceChars)
            return (null, new DiscoveryProblem(DiscoveryProblemKind.QuoteTooBroad,
                $"The sentence of the quote '{place.Quote}' is longer than {options.MaxSentenceChars} characters."));
        return (matches[0], null);
    }

    // Answers whose every sentence is still in its document; the others are ignored everywhere.
    static List<PointAnswer> PresentAnswers(IReadOnlyList<PointAnswer> answers, IReadOnlyList<SourceDocument> documents) =>
        [.. answers.Where(a => a.Point.Places.All(p => documents.Any(d => d.Name == p.Document
            && Segments(d.Text).Any(s => Fold(s) == Fold(p.Quote)))))];

    /// <summary>
    /// A problem for every number in a step's Inputs (conditions included) that no document and no still-present answer gives.
    /// A number is read as one decimal. Allowed: 0, every number of a document sentence or answer, and for each N% in those
    /// texts N/100, 1 + N/100 and 1 - N/100.
    /// </summary>
    public static IReadOnlyList<DiscoveryProblem> CheckNumbers(
        WorkflowDefinition workflow, IReadOnlyList<SourceDocument> documents, IReadOnlyList<PointAnswer> answers)
    {
        var allowed = new HashSet<decimal> { 0m };
        var sources = documents.SelectMany(d => Segments(d.Text)).Concat(PresentAnswers(answers, documents).Select(a => a.Text));
        foreach (var text in sources)
        {
            foreach (Match number in Number.Matches(text))
                if (TryRead(number.Value, out var value)) allowed.Add(value);
            foreach (Match percent in Percent.Matches(text))
            {
                if (!TryRead(percent.Groups[1].Value, out var n)) continue;
                allowed.Add(n / 100);
                allowed.Add(1 + n / 100);
                allowed.Add(1 - n / 100);
            }
        }

        var problems = new List<DiscoveryProblem>();
        foreach (var step in workflow.Steps)
            foreach (var (key, text) in step.Inputs ?? new Dictionary<string, string>())
                foreach (Match number in Number.Matches(text))
                    if (!TryRead(number.Value, out var value) || !allowed.Contains(value))
                        problems.Add(new DiscoveryProblem(DiscoveryProblemKind.NumberNotInSources,
                            $"Step '{step.StepId}' input '{key}' uses the number {number.Value}, which no document and no answer gives."));
        return problems;
    }

    static bool TryRead(string text, out decimal value) =>
        decimal.TryParse(text.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    /// <summary>One problem when the workflow has fewer Escalate steps than there are still-present HumanDecides answers.</summary>
    public static IReadOnlyList<DiscoveryProblem> CheckEscalations(
        WorkflowDefinition workflow, IReadOnlyList<PointAnswer> answers, IReadOnlyList<SourceDocument> documents)
    {
        var needed = PresentAnswers(answers, documents).Count(a => a.HumanDecides);
        var have = workflow.Steps.Count(s => s.Kind == WorkflowStepKind.Escalate);
        return have >= needed
            ? []
            : [new DiscoveryProblem(DiscoveryProblemKind.EscalateMissing,
                $"{needed} answers say a person decides, but the workflow has {have} escalate steps.")];
    }

    /// <summary>The current answers as the model reads them: question, sentence and document, answer. Never the id.</summary>
    public static string AnswersText(IReadOnlyList<PointAnswer> answers, IReadOnlyList<SourceDocument> documents) =>
        string.Join("\n\n", PresentAnswers(answers, documents).Select(a =>
            $"Question: {a.Point.Question}\n"
            + string.Concat(a.Point.Places.Select(p => $"Sentence ({p.Document}): {p.Quote}\n"))
            + $"Answer: {(a.HumanDecides ? "A person decides each time." : a.Text)}"));
}
