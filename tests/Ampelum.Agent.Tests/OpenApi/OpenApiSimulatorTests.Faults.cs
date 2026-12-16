using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.OpenApi;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.OpenApi;

// Second half of OpenApiSimulatorTests: faults, idempotency keys, copies, the call gate, the hooks and the call log.
public sealed partial class OpenApiSimulatorTests
{
    private static OpenApiSimulatorOptions Faulting(params SimulatedFault[] faults) => new() { Faults = faults };

    [Fact]
    public async Task Cancelled_token_throws_and_logs_nothing()
    {
        var sim = Sim();
        var hooked = 0;
        var watched = Sim(options: new OpenApiSimulatorOptions { OnCall = (_, _) => hooked++ });
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => sim.CallAsync("createOrder", Json("{}"), null, cancelled.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => watched.CallAsync("createOrder", Json("{}"), null, cancelled.Token));

        sim.Calls.ShouldBeEmpty();
        sim.Resources["orders"].Count.ShouldBe(0);
        hooked.ShouldBe(0);
    }

    [Fact]
    public async Task Each_fault_kind_answers_its_status()
    {
        (string Kind, int Status, string? Error)[] kinds =
        [
            ("timeout", 504, "timeout"),
            ("429", 429, "rate limited"),
            ("500", 500, "server error"),
            ("malformed", 200, null),
        ];

        foreach (var (kind, status, error) in kinds)
        {
            var sim = Sim("""{"orders":[{"id":"o1","item":"pen"}]}""", Faulting(new SimulatedFault("getOrder", kind, 1)));

            var answer = await Call(sim, "getOrder", """{"id":"o1"}""");

            answer.Status.ShouldBe(status);
            answer.Error.ShouldBe(error);
            answer.Fault.ShouldBe(kind);
        }

        var malformed = await Call(Sim(options: Faulting(new SimulatedFault("listOrders", "malformed", 1))), "listOrders");
        malformed.Body.ShouldBeAssignableTo<JsonValue>()!.GetValue<string>().ShouldBe("{not json");
    }

    [Fact]
    public async Task Fault_count_runs_out()
    {
        var sim = Sim(options: Faulting(new SimulatedFault("createOrder", "500", 2), new SimulatedFault("listOrders", "429", 1)));

        var first = await Call(sim, "createOrder", """{"item":"pen"}""");
        var second = await Call(sim, "createOrder", """{"item":"pen"}""");
        var third = await Call(sim, "createOrder", """{"item":"pen"}""");
        var listFaulted = await Call(sim, "listOrders");
        var listed = await Call(sim, "listOrders");

        new[] { first, second, third }.Select(answer => answer.Status).ShouldBe([500, 500, 201]);
        new[] { first, second, third }.Select(answer => answer.Fault).ShouldBe(["500", "500", null]);
        listFaulted.Status.ShouldBe(429);
        listed.Status.ShouldBe(200);
        listed.Body.ShouldBeOfType<JsonArray>().Count.ShouldBe(1);
        sim.Resources["orders"].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Malformed_is_not_remembered()
    {
        var sim = Sim(options: Faulting(new SimulatedFault("createOrder", "malformed", 1)));

        var first = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");
        var second = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");

        first.Status.ShouldBe(200);
        first.Fault.ShouldBe("malformed");
        second.Status.ShouldBe(201);
        second.Fault.ShouldBeNull();
        sim.Resources["orders"].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Only_2xx_is_remembered_under_the_key()
    {
        // A 404: the row does not exist at the first call and does at the second, with the same key.
        var sim = Sim();
        var absent = await Call(sim, "getOrder", """{"id":"orders-1"}""", "k1");
        await Call(sim, "createOrder", """{"item":"pen"}""");
        var present = await Call(sim, "getOrder", """{"id":"orders-1"}""", "k1");

        absent.Status.ShouldBe(404);
        present.Status.ShouldBe(200);

        // A 409 refusal: the hook refuses once, then lets the same key through.
        var refuse = true;
        var refusing = Sim(options: new OpenApiSimulatorOptions
        {
            BeforeWrite = (_, _, _) => refuse ? new SimulatedResponse(409, null, "refused") : null,
        });
        var refused = await Call(refusing, "createOrder", """{"item":"pen"}""", "k2");
        refuse = false;
        var allowed = await Call(refusing, "createOrder", """{"item":"pen"}""", "k2");

        refused.Status.ShouldBe(409);
        allowed.Status.ShouldBe(201);
        refusing.Resources["orders"].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Same_key_replays_the_2xx_and_stores_one_row()
    {
        var sim = Sim();

        var first = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");
        var second = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");

        first.Status.ShouldBe(201);
        second.Status.ShouldBe(201);
        second.Body!.ToJsonString().ShouldBe(first.Body!.ToJsonString());
        sim.Resources["orders"].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Key_is_per_operation()
    {
        var sim = Sim();

        var order = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");
        var note = await Call(sim, "createNote", """{"text":"hi"}""", "k1");

        order.Body.ShouldBeOfType<JsonObject>()["id"]!.GetValue<string>().ShouldBe("orders-1");
        note.Body.ShouldBeOfType<JsonObject>()["id"]!.GetValue<string>().ShouldBe("notes-1");
        OpenApiSimulator.IdFor("orders", 1).ShouldBe("orders-1");
        OpenApiSimulator.IdFor("notes", 1).ShouldBe(note.Body.ShouldBeOfType<JsonObject>()["id"]!.GetValue<string>());
        sim.Resources["orders"].Count.ShouldBe(1);
        sim.Resources["notes"].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Given_rows_are_copied()
    {
        var given = Json("""{"orders":[{"id":"o1","item":"pen"}]}""");
        var sim = new OpenApiSimulator(Shop, given);

        given["orders"]![0]!["item"] = "changed outside";
        var before = sim.Resources["orders"].Single()!["item"]!.GetValue<string>();
        await Call(sim, "updateOrder", """{"id":"o1","item":"ink"}""");

        before.ShouldBe("pen");
        given["orders"]![0]!["item"]!.GetValue<string>().ShouldBe("changed outside");
    }

    [Fact]
    public async Task Body_is_a_copy()
    {
        var sim = Sim();

        var created = await Call(sim, "createOrder", """{"item":"pen"}""");
        created.Body!["item"] = "changed";
        var read = await Call(sim, "getOrder", """{"id":"orders-1"}""");
        read.Body!["item"] = "changed again";

        sim.Resources["orders"].Single()!["item"]!.GetValue<string>().ShouldBe("pen");
    }

    [Fact]
    public async Task Calls_run_one_at_a_time()
    {
        // OnCreate runs inside the call: with the gate, only one call is in it at a time.
        var inside = 0;
        var counts = new ConcurrentBag<int>();
        var options = new OpenApiSimulatorOptions
        {
            OnCreate = (_, _, _) =>
            {
                counts.Add(Interlocked.Increment(ref inside));
                Thread.Sleep(20);
                Interlocked.Decrement(ref inside);
            },
        };
        var sim = Sim(options: options);
        var ct = TestContext.Current.CancellationToken;

        var answers = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => sim.CallAsync("createOrder", Json("""{"item":"pen"}"""), null, ct), ct)));

        counts.Count.ShouldBe(10);
        counts.Max().ShouldBe(1);
        answers.Select(answer => (string?)answer.Body!["id"]).Distinct().Count().ShouldBe(10);
    }

    [Fact]
    public async Task On_create_changes_survive_the_schema_fill()
    {
        string? idAtHook = null;
        var options = new OpenApiSimulatorOptions
        {
            OnCreate = (operation, args, row) =>
            {
                idAtHook = (string?)row["id"];
                row["status"] = "paid";
                row["qty"] = 99;
                row["extra"] = $"{operation.Id}:{args["item"]}";
            },
        };
        var sim = Sim(options: options);

        var answer = await Call(sim, "createOrder", """{"item":"pen"}""");

        var seed = OpenApiSeed.Record(OrderSchema, OpenApiSimulator.ResponseSeed, 1);
        var body = answer.Body.ShouldBeOfType<JsonObject>();
        idAtHook.ShouldBe("orders-1");
        body["status"]!.GetValue<string>().ShouldBe("paid");
        body["qty"]!.GetValue<int>().ShouldBe(99);
        body["extra"]!.GetValue<string>().ShouldBe("createOrder:pen");
        body["placedOn"]!.ToJsonString().ShouldBe(seed["placedOn"]!.ToJsonString());
        sim.Resources["orders"].Single()!.ToJsonString().ShouldBe(body.ToJsonString());
    }

    [Fact]
    public async Task Calls_log_every_call_in_order()
    {
        var sim = Sim(options: Faulting(new SimulatedFault("listOrders", "500", 1)));
        var args = Json("""{"item":"pen"}""");

        await sim.CallAsync("createOrder", args, "k1", TestContext.Current.CancellationToken);
        args["item"] = "changed after the call";
        await Call(sim, "getOrder", """{"id":"zz"}""");
        await Call(sim, "nope");
        await Call(sim, "listOrders");

        sim.Calls.Select(call => (call.Operation, call.Status)).ShouldBe([("createOrder", 201), ("getOrder", 404), ("nope", 404), ("listOrders", 500)]);
        sim.Calls[0].IdempotencyKey.ShouldBe("k1");
        sim.Calls[0].Args["item"]!.GetValue<string>().ShouldBe("pen");
        sim.Calls[3].Response.Fault.ShouldBe("500");
    }

    [Fact]
    public async Task On_call_sees_each_call_and_null_for_an_unknown_operation()
    {
        var seen = new List<(string? Resolved, string Called, int Status)>();
        var options = new OpenApiSimulatorOptions { OnCall = (operation, call) => seen.Add((operation?.Id, call.Operation, call.Status)) };
        var sim = Sim(options: options);

        await Call(sim, "createOrder", """{"item":"pen"}""");
        await Call(sim, "nope");

        seen.ShouldBe([("createOrder", "createOrder", 201), (null, "nope", 404)]);
    }

    [Fact]
    public async Task Replay_comes_before_a_fault()
    {
        // The fault is spent by the first call. The retry stores the row under the key. Every later call with that key
        // replays the stored 2xx, never a fault, and the row is stored once.
        var sim = Sim(options: Faulting(new SimulatedFault("createOrder", "500", 1)));

        var faulted = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");
        var stored = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");
        var replayed = await Call(sim, "createOrder", """{"item":"pen"}""", "k1");

        faulted.Fault.ShouldBe("500");
        stored.Status.ShouldBe(201);
        replayed.Status.ShouldBe(201);
        replayed.Fault.ShouldBeNull();
        replayed.Body!.ToJsonString().ShouldBe(stored.Body!.ToJsonString());
        sim.Resources["orders"].Count.ShouldBe(1);
    }
}
