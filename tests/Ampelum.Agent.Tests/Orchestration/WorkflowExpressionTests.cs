using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Orchestration;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Orchestration;

public sealed class WorkflowExpressionTests
{
    const string Invoices = """[{"id":"INV-1","status":"accepted","amount":1010,"dueDate":"2026-12-31","flagged":true}]""";

    static readonly DateTimeOffset Now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

    static Dictionary<string, JsonNode?> Values(params (string Name, string Json)[] pairs) =>
        pairs.ToDictionary(pair => pair.Name, pair => JsonNode.Parse(pair.Json), StringComparer.Ordinal);

    static Dictionary<string, JsonNode?> WithInvoices() => Values(("invoices", Invoices));

    static bool Holds(string text, Dictionary<string, JsonNode?> values, IReadOnlySet<string>? names = null) =>
        WorkflowCondition.Parse(text, names).Holds(values, Now);

    static List<WorkflowComparison> Traced(string text, Dictionary<string, JsonNode?> values, out bool holds)
    {
        var trace = new List<WorkflowComparison>();
        holds = WorkflowCondition.Parse(text, null).Holds(values, Now, trace);
        return trace;
    }

    static string[] Reads(WorkflowComparison comparison) => [.. comparison.Read.Select(read => read.Text)];

    [Fact]
    public void A_record_root_is_read_and_compared() =>
        Holds("invoices[INV-1].status == accepted", WithInvoices()).ShouldBeTrue();

    [Fact]
    public void A_variable_key_picks_by_its_field_then_by_id()
    {
        var rows = (JsonArray)JsonNode.Parse("""[{"id":"x1","poNumber":"PO-2"},{"id":"PO-1","poNumber":"PO-1"}]""")!;
        var values = Values(("poNumber", "\"PO-1\""));

        WorkflowValue.FindElement(rows, "poNumber", values)!["id"]!.GetValue<string>().ShouldBe("PO-1");
        WorkflowValue.FindElement(rows, "x1", values)!["poNumber"]!.GetValue<string>().ShouldBe("PO-2");
        WorkflowValue.FindElement(rows, "nope", values).ShouldBeNull();
    }

    [Fact]
    public void A_variable_key_names_a_field_of_the_record_and_the_field_wins_over_an_id()
    {
        var values = Values(("orderId", "\"o9\""));
        var alone = Values(("refunds", """[{"id":"r1","orderId":"o9"}]"""), ("orderId", "\"o9\""));
        // The first record has the value as its id, the second as its field: the field is tried first.
        var both = (JsonArray)JsonNode.Parse("""[{"id":"o9","orderId":"o1"},{"id":"r1","orderId":"o9"}]""")!;

        var found = WorkflowValue.Parse("refunds[orderId].id", null).Evaluate(alone, out _);
        var first = WorkflowValue.FindElement(both, "orderId", values);

        found.ShouldNotBeNull();
        found.GetValue<string>().ShouldBe("r1");
        first.ShouldNotBeNull();
        first["id"]!.GetValue<string>().ShouldBe("r1");
    }

    [Theory]
    [InlineData("invoices[INV-1].status == accepted", true)]
    [InlineData("invoices[INV-1].status != accepted", false)]
    [InlineData("invoices[INV-1].amount > 1000", true)]
    [InlineData("invoices[INV-1].amount <= 1000", false)]
    [InlineData("invoices[INV-1].dueDate > '2026-12-01'", true)]
    [InlineData("invoices[INV-1].dueDate == '2026-12-31'", true)]
    [InlineData("invoices.count == 1", true)]
    [InlineData("invoices[0].id == \"INV-1\"", true)]
    [InlineData("invoices[INV-1].status == paid or invoices[INV-1].status == accepted", true)]
    [InlineData("invoices[INV-1].status == paid or invoices[INV-1].status == rejected", false)]
    [InlineData("invoices[INV-1].status == accepted and invoices[INV-1].amount > 2000", false)]
    [InlineData("invoices[INV-1] exists", true)]
    [InlineData("invoices[INV-2] exists", false)]
    [InlineData("invoices[INV-1].flagged", true)]
    [InlineData("invoices[INV-9].status == accepted", false)]
    [InlineData("invoices[INV-1].amount - 10 > 0", true)]
    [InlineData("1000 * 0.98 == 980", true)]
    [InlineData("2 + 3 * 4 == 14", true)]
    [InlineData("(2 + 3) * 4 == 20", true)]
    [InlineData("-(2 + 3) == -5", true)]
    [InlineData("-5 < 0", true)]
    public void Operators_and_arithmetic_hold_as_written(string text, bool expected) =>
        Holds(text, WithInvoices()).ShouldBe(expected);

    [Theory]
    [InlineData("invoices[INV-1].status", "\"accepted\"")]
    [InlineData("invoices[INV-1].amount * 2", "2020")]
    [InlineData("invoices.count", "1")]
    [InlineData("'text'", "\"text\"")]
    public void A_value_returns_the_json_value(string text, string expectedJson)
    {
        var value = WorkflowValue.Parse(text, null).Evaluate(WithInvoices(), out var missing);

        missing.ShouldBeNull();
        value!.ToJsonString().ShouldBe(expectedJson);
    }

    [Fact]
    public void Open_names_read_rules_text() =>
        Holds("status == accepted", Values(("status", "\"accepted\""))).ShouldBeTrue();

    [Fact]
    public void A_returned_row_is_the_live_node()
    {
        var values = WithInvoices();
        var row = WorkflowValue.Parse("invoices[INV-1]", null).Evaluate(values, out _);

        row!["status"] = "paid";

        values["invoices"]![0]!["status"]!.GetValue<string>().ShouldBe("paid");
    }

    [Fact]
    public void Trace_lists_each_side_and_each_path_in_a_calculation()
    {
        var values = Values(("a", """{"amount":1010}"""), ("b", """{"amount":1000}"""));

        var trace = Traced("a.amount <= b.amount * 1.02", values, out var holds);

        holds.ShouldBeTrue();
        var comparison = trace.ShouldHaveSingleItem();
        comparison.Text.ShouldBe("a.amount <= b.amount * 1.02");
        comparison.Holds.ShouldBeTrue();
        Reads(comparison).ShouldBe(["a.amount", "b.amount * 1.02", "b.amount"]);
        comparison.Read[0].Value!.ToJsonString().ShouldBe("1010");
        comparison.Read[2].Value!.ToJsonString().ShouldBe("1000");
    }

    [Fact]
    public void Terms_list_each_comparison_as_written()
    {
        var condition = WorkflowCondition.Parse(
            "a.n > 1 and a.x exists and a.flag and now - a.d <= 30d and not a.y exists", null);

        condition.Terms.ShouldBe(
        [
            new WorkflowTerm("a.n", ">", "1"),
            new WorkflowTerm("a.x", "exists", ""),
            new WorkflowTerm("a.flag", "", ""),
            new WorkflowTerm("a.d", "now", ""),
            new WorkflowTerm("a.y", "exists", ""),
        ]);
    }

    [Fact]
    public void AsDate_reads_iso_text_only()
    {
        WorkflowValue.AsDate(JsonValue.Create("2026-12-08"))!.Value.ShouldBe(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero));
        WorkflowValue.AsDate(JsonValue.Create("2026-12-08T10:30:00Z"))!.Value.ShouldBe(new DateTimeOffset(2026, 12, 8, 10, 30, 0, TimeSpan.Zero));
        WorkflowValue.AsDate(JsonValue.Create("soon")).ShouldBeNull();
        WorkflowValue.AsDate(JsonValue.Create(5)).ShouldBeNull();
        WorkflowValue.AsDate(null).ShouldBeNull();
    }

    [Fact]
    public void Bad_text_throws_with_text_and_position()
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("invoices[ == ", null));

        error.Text.ShouldBe("invoices[ == ");
        error.Position.ShouldBe(10);
        error.Message.ShouldContain("invoices[ == ");
        error.Message.ShouldContain("position 10");
    }

    [Theory]
    [InlineData("")]
    [InlineData("invoices[INV-1].status ==")]
    [InlineData("a == 1 extra")]
    [InlineData("x = 1")]
    [InlineData("'unterminated")]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("1 * * 2")]
    public void Malformed_text_throws(string text) =>
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(text, null));

    [Fact]
    public void An_unknown_root_is_refused_when_names_are_given() =>
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("reed.x == 1", new HashSet<string> { "read" }))
            .Message.ShouldContain("write 'trigger' or a step id");

    [Fact]
    public void An_unquoted_date_is_refused() =>
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("a.d > 2026-12-01", null))
            .Message.ShouldContain("write the date in quotes");

    [Theory]
    [InlineData("a.ref == 2026-001", 9, "2026-001")]
    [InlineData("a.ref == 3-A", 9, "3-A")]
    [InlineData("a.ref == 2026-001-7", 9, "2026-001-7")]
    public void A_number_with_a_dash_is_refused_with_position_and_hint(string text, int position, string run)
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(text, null));

        error.Position.ShouldBe(position);
        error.Message.ShouldContain($"write '{run}' in quotes, or put spaces around the minus");
    }

    [Theory]
    [InlineData("a.ref == '2026-001'", true)]
    [InlineData("a.n - 1 > 0", true)]
    [InlineData("a.n > -5", true)]
    [InlineData("a.ref == INV-2026", false)]
    public void A_quoted_dash_number_a_spaced_minus_and_a_word_with_a_dash_pass(string text, bool expected) =>
        Holds(text, Values(("a", """{"ref":"2026-001","n":3}"""))).ShouldBe(expected);

    [Fact]
    public void The_date_message_still_wins_for_an_iso_day()
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("a.d > 2026-12-01", null));

        error.Position.ShouldBe(6);
        error.Message.ShouldContain("write the date in quotes, such as '2026-12-01'");
        error.Message.ShouldNotContain("spaces around the minus");
    }

    [Theory]
    [InlineData("a.n == 1.5-2", "1.5-2")]
    [InlineData("a.n == 1e5-3", "1e5-3")]
    public void A_decimal_and_an_exponent_with_a_dash_are_refused(string text, string run)
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(text, null));

        error.Position.ShouldBe(7);
        error.Message.ShouldContain($"write '{run}' in quotes, or put spaces around the minus");
    }

    [Fact]
    public void A_number_before_a_dash_and_a_non_word_is_not_the_dash_rule()
    {
        var values = Values(("a", """{"n":4}"""));

        Holds("a.n == 5-(1)", values).ShouldBeTrue();
        Holds("a.n == 5- 1", values).ShouldBeTrue();
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("a.n == 5-", null));
        error.Message.ShouldContain("a value is missing here");
        error.Message.ShouldNotContain("spaces around the minus");
    }

    [Fact]
    public void A_dashed_number_after_and_is_refused_at_its_own_offset()
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("a.x == 1 and a.ref == 2026-001", null));

        error.Position.ShouldBe(22);
        error.Message.ShouldContain("write '2026-001' in quotes, or put spaces around the minus");
    }

    [Fact]
    public void A_bracket_key_keeps_the_index_advice()
    {
        var error = Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse("invoices[2026-001].status", null));

        error.Message.ShouldContain("write an index");
        error.Message.ShouldNotContain("spaces around the minus");
    }

    [Fact]
    public void A_missing_path_is_named_and_traced_as_not_set()
    {
        var values = WithInvoices();

        var trace = Traced("invoices[INV-9].status == accepted", values, out var holds);
        var value = WorkflowValue.Parse("invoices[INV-9].status", null).Evaluate(values, out var missing);

        holds.ShouldBeFalse();
        trace.ShouldHaveSingleItem().Read.ShouldContain(read => read.Text == "invoices[INV-9].status" && read.Value == null);
        value.ShouldBeNull();
        missing.ShouldBe("invoices[INV-9]");
    }

    [Fact]
    public void Arithmetic_without_a_number_has_no_value_and_no_path()
    {
        var values = Values(("amount", "5"), ("name", "\"abc\""));

        WorkflowValue.Parse("amount / 0", null).Evaluate(values, out var byZero).ShouldBeNull();
        WorkflowValue.Parse("name * 2", null).Evaluate(values, out var byText).ShouldBeNull();
        byZero.ShouldBeNull();
        byText.ShouldBeNull();
        Holds("name * 2 > 1", values).ShouldBeFalse();
    }

    [Theory]
    [InlineData("false and true")]
    [InlineData("true or false")]
    public void Both_sides_of_and_and_or_run(string text) =>
        Traced(text, Values(), out _).Count.ShouldBe(2);

    [Fact]
    public void A_literal_side_reads_nothing_but_a_calculation_of_literals_does()
    {
        var values = Values(("x", """{"s":"accepted","a":5}"""));

        Reads(Traced("x.s == accepted", values, out _).ShouldHaveSingleItem()).ShouldBe(["x.s"]);

        var calculation = Traced("x.a <= 1000 + 50", values, out _).ShouldHaveSingleItem();
        Reads(calculation).ShouldBe(["x.a", "1000 + 50"]);
        calculation.Read[1].Value!.ToJsonString().ShouldBe("1050");
    }

    [Fact]
    public void Not_traces_its_test_negated()
    {
        var trace = Traced("not x.f exists", Values(("x", "{}")), out var holds);

        holds.ShouldBeTrue();
        var comparison = trace.ShouldHaveSingleItem();
        comparison.Text.ShouldBe("not x.f exists");
        comparison.Holds.ShouldBeTrue();
    }

    [Fact]
    public void An_age_test_traces_now()
    {
        var onTheDay = Traced("now - d <= 30d", Values(("d", "\"2026-11-08T00:00Z\"")), out var held);
        var oneSecondOver = Traced("now - d <= 30d", Values(("d", "\"2026-11-07T23:59:59Z\"")), out var heldLater);

        held.ShouldBeTrue();
        heldLater.ShouldBeFalse();
        var comparison = onTheDay.ShouldHaveSingleItem();
        Reads(comparison).ShouldBe(["d", "now"]);
        comparison.Read[1].Value!.GetValue<string>().ShouldBe("2026-12-08T00:00:00Z");
        oneSecondOver.ShouldHaveSingleItem().Holds.ShouldBeFalse();
    }

    [Fact]
    public void Sixty_four_brackets_pass_and_sixty_five_do_not()
    {
        string Nested(int depth) => new string('(', depth) + "1" + new string(')', depth) + " == 1";

        Holds(Nested(64), Values()).ShouldBeTrue();
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(Nested(65), null));
    }

    [Fact]
    public void A_thousand_tokens_pass_and_more_do_not()
    {
        string Sum(int ones) => string.Join(" + ", Enumerable.Repeat("1", ones)) + " == 1";

        Holds(Sum(499), Values()).ShouldBeFalse();
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(Sum(500), null));
    }

    [Fact]
    public void An_all_digit_key_is_an_index()
    {
        var values = Values(("l", """[{"id":"first"},{"id":"second"}]"""), ("0", "\"second\""));

        WorkflowValue.Parse("l[0]", null).Evaluate(values, out _)!["id"]!.GetValue<string>().ShouldBe("first");
    }

    [Fact]
    public void A_variable_key_with_no_value_matches_nothing() =>
        Holds("l[k] exists", Values(("l", """[{"id":"a","k":null},{"id":"b"}]"""), ("k", "null"))).ShouldBeFalse();

    [Fact]
    public void Very_deep_input_is_refused_without_a_stack_overflow()
    {
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(new string('(', 100000), null));
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(string.Concat(Enumerable.Repeat("not ", 100000)) + "x", null));
        Should.Throw<WorkflowExpressionException>(() => WorkflowCondition.Parse(string.Join("+", Enumerable.Repeat("1", 100000)), null));
    }

    [Fact]
    public void An_open_right_word_is_a_value_when_present_else_text()
    {
        Holds("a == b", Values(("a", "\"x\""), ("b", "\"y\""))).ShouldBeFalse();
        Holds("a == b", Values(("a", "\"y\""), ("b", "\"y\""))).ShouldBeTrue();
        Holds("a == b", Values(("a", "\"b\""))).ShouldBeTrue();
    }

    [Fact]
    public void A_json_null_field_is_false_even_for_not_equal() =>
        Holds("x.f != 'a'", Values(("x", """{"f":null}"""))).ShouldBeFalse();

    [Fact]
    public void Traced_values_are_copies()
    {
        var values = Values(("x", """{"f":"before"}"""));
        var trace = Traced("x.f == before", values, out _);

        values["x"]!["f"] = "after";

        trace.ShouldHaveSingleItem().Read[0].Value!.GetValue<string>().ShouldBe("before");
    }

    [Fact]
    public void With_open_names_the_joined_name_is_tried_first()
    {
        var withBoth = Values(("human.check", "\"done\""), ("human", """{"check":"wrong","other":"field"}"""));

        Holds("human.check == done", withBoth).ShouldBeTrue();
        Holds("human.other == field", withBoth).ShouldBeTrue();

        var alone = Values(("human.check", "null"));
        WorkflowValue.Parse("human.nothing", null).Evaluate(alone, out var noHuman).ShouldBeNull();
        noHuman.ShouldBe("human");

        var pay = Values(("human.pay", """{"amount":6}"""));
        WorkflowValue.Parse("human.pay.nope", null).Evaluate(pay, out var noField).ShouldBeNull();
        noField.ShouldBe("human.pay.nope");
    }
}
