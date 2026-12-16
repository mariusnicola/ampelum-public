using System.Text.Json.Nodes;
using Shouldly;
using SignalGrid.Ampelum.Agent.Yaml;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Yaml;

public sealed class FileWorkflowStoreTests : IDisposable
{
    // Tests that save twice wait this long between the saves, so the two entries have different creation times.
    // Basis: the system clock ticks in milliseconds at the coarsest; 30 ms is several ticks.
    const int ClockGapMilliseconds = 30;

    readonly string _root = Path.Combine(Path.GetTempPath(), "ampelum-store-" + Guid.NewGuid().ToString("N")[..8]);
    string Folder => Path.Combine(_root, "flows");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    FileWorkflowStore Store() => new(Folder);

    // An entry written the way the sample store wrote it: a .yaml and a .json with no revision.
    void WriteEntry(string id, string yaml, string? json = null)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, id + ".yaml"), yaml);
        File.WriteAllText(Path.Combine(Folder, id + ".json"), json ?? $$"""{"id":"{{id}}","title":"{{id}}","description":"","created":"2026-12-09T10:00:00+00:00"}""");
    }

    string[] AllFiles() => Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task Save_use_and_current()
    {
        var store = Store();
        var first = await store.SaveAsync("first: 1", "First", ct: Ct);
        await Task.Delay(ClockGapMilliseconds, Ct);
        var second = await store.SaveAsync("second: 2", "Second", ct: Ct);

        (await store.CurrentAsync(Ct)).ShouldBeNull();
        first.Revision.ShouldBe(1);
        (await store.UseAsync(first.Id, Ct)).ShouldBeTrue();

        var list = await store.ListAsync(Ct);
        list.Select(w => w.Id).ShouldBe([second.Id, first.Id]);
        list.Count(w => w.Current).ShouldBe(1);
        list.Single(w => w.Current).Id.ShouldBe(first.Id);
        var current = await store.CurrentAsync(Ct);
        current!.Value.Workflow.Id.ShouldBe(first.Id);
        current.Value.Workflow.Current.ShouldBeTrue();
        current.Value.Yaml.ShouldBe("first: 1");
    }

    [Fact]
    public async Task Rename_keeps_yaml_and_revision()
    {
        var store = Store();
        var saved = await store.SaveAsync("a: 1", "Old", ct: Ct);

        (await store.RenameAsync(saved.Id, "New", "A description", Ct)).ShouldBeTrue();

        var (workflow, yaml) = (await store.GetAsync(saved.Id, Ct))!.Value;
        workflow.Title.ShouldBe("New");
        workflow.Description.ShouldBe("A description");
        workflow.Revision.ShouldBe(1);
        yaml.ShouldBe("a: 1");
    }

    [Fact]
    public async Task New_yaml_makes_a_revision()
    {
        var store = Store();
        var saved = await store.SaveAsync("v1", "T", ct: Ct);

        (await store.UpdateAsync(saved.Id, null, "v2", Ct)).ShouldBeTrue();
        (await store.UpdateAsync(saved.Id, null, "v3", Ct)).ShouldBeTrue();

        var (workflow, yaml) = (await store.GetAsync(saved.Id, Ct))!.Value;
        workflow.Revision.ShouldBe(3);
        yaml.ShouldBe("v3");
        File.ReadAllText(Path.Combine(Folder, ".history", saved.Id + "-2.yaml")).ShouldBe("v1");
        File.ReadAllText(Path.Combine(Folder, ".history", saved.Id + "-3.yaml")).ShouldBe("v2");
    }

    [Fact]
    public async Task Data_is_kept_over_a_new_instance()
    {
        var data = new JsonObject
        {
            ["decisions"] = new JsonObject { ["step"] = new JsonObject { ["mode"] = "auto", ["limit"] = 3 } },
            ["note"] = null,
        };
        var saved = await Store().SaveAsync("a: 1", "T", data, Ct);

        var read = (await Store().ListAsync(Ct)).Single();

        read.Id.ShouldBe(saved.Id);
        JsonNode.DeepEquals(read.Data, data).ShouldBeTrue(read.Data.ToJsonString());
        read.Data.ContainsKey("note").ShouldBeTrue();
        read.Data["note"].ShouldBeNull();
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("../x")]
    [InlineData("..\\x")]
    [InlineData("a/b")]
    [InlineData("")]
    public async Task Unknown_or_unsafe_id(string id)
    {
        var store = Store();
        await store.SaveAsync("a: 1", "T", ct: Ct);
        // A complete entry beside the store's folder, whose own JSON names the escaped id: only the id check keeps the
        // store from reading, changing or deleting it.
        const string outsideYaml = "outside: yaml";
        const string outsideJson = """{"id":"../x","title":"x","description":"","created":"2026-12-09T10:00:00+00:00"}""";
        File.WriteAllText(Path.Combine(_root, "x.yaml"), outsideYaml);
        File.WriteAllText(Path.Combine(_root, "x.json"), outsideJson);
        var before = AllFiles().Order(StringComparer.Ordinal).ToArray();

        (await store.GetAsync(id, Ct)).ShouldBeNull();
        (await store.RenameAsync(id, "x", "y", Ct)).ShouldBeFalse();
        (await store.UpdateAsync(id, w => w, "b: 2", Ct)).ShouldBeFalse();
        (await store.UseAsync(id, Ct)).ShouldBeFalse();
        (await store.DeleteAsync(id, Ct)).ShouldBeFalse();

        AllFiles().Order(StringComparer.Ordinal).ShouldBe(before);
        File.ReadAllText(Path.Combine(_root, "x.yaml")).ShouldBe(outsideYaml);
        File.ReadAllText(Path.Combine(_root, "x.json")).ShouldBe(outsideJson);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("created")]
    [InlineData("revision")]
    [InlineData("current")]
    public async Task Reserved_data_key_is_refused(string key)
    {
        await Should.ThrowAsync<ArgumentException>(() => Store().SaveAsync("a: 1", "T", new JsonObject { [key] = "x" }, Ct));

        AllFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task Save_without_yaml_or_title_throws()
    {
        await Should.ThrowAsync<ArgumentNullException>(() => Store().SaveAsync(null!, "T", ct: Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => Store().SaveAsync("a: 1", null!, ct: Ct));
        AllFiles().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("bad.json")]
    [InlineData("index.json")]
    public async Task A_broken_entry_names_the_file(string broken)
    {
        if (broken == "bad.json")
        {
            WriteEntry("bad", "a: 1", "{ not json");
        }
        else
        {
            WriteEntry("good", "a: 1");
            File.WriteAllText(Path.Combine(Folder, "index.json"), "{ not json");
        }

        var thrown = await Should.ThrowAsync<InvalidDataException>(() => Store().ListAsync(Ct));

        thrown.Message.ShouldContain(broken);
    }

    [Fact]
    public async Task A_change_that_returns_another_id_is_refused()
    {
        var store = Store();
        var saved = await store.SaveAsync("v1", "T", ct: Ct);
        var before = AllFiles().Order(StringComparer.Ordinal).ToArray();

        await Should.ThrowAsync<ArgumentException>(() => store.UpdateAsync(saved.Id, w => w with { Id = "other" }, "v2", Ct));

        AllFiles().Order(StringComparer.Ordinal).ShouldBe(before);
        (await store.GetAsync(saved.Id, Ct))!.Value.Yaml.ShouldBe("v1");
    }

    [Fact]
    public async Task A_change_that_throws_writes_nothing()
    {
        var store = Store();
        var saved = await store.SaveAsync("v1", "T", ct: Ct);
        var before = AllFiles().Order(StringComparer.Ordinal).ToArray();

        await Should.ThrowAsync<InvalidOperationException>(
            () => store.UpdateAsync(saved.Id, _ => throw new InvalidOperationException("no"), "v2", Ct));

        AllFiles().Order(StringComparer.Ordinal).ShouldBe(before);
    }

    [Fact]
    public async Task Empty_folder_lists_nothing()
    {
        var store = Store();

        (await store.ListAsync(Ct)).ShouldBeEmpty();
        (await store.CurrentAsync(Ct)).ShouldBeNull();
        (await store.GetAsync("wf-1", Ct)).ShouldBeNull();
        Directory.Exists(Folder).ShouldBeFalse();
    }

    [Fact]
    public async Task Delete_current_leaves_none_current()
    {
        var store = Store();
        var first = await store.SaveAsync("a: 1", "First", ct: Ct);
        var second = await store.SaveAsync("b: 2", "Second", ct: Ct);
        await store.UseAsync(first.Id, Ct);

        (await store.DeleteAsync(first.Id, Ct)).ShouldBeTrue();

        (await store.CurrentAsync(Ct)).ShouldBeNull();
        var list = await store.ListAsync(Ct);
        list.Select(w => w.Id).ShouldBe([second.Id]);
        list.ShouldAllBe(w => !w.Current);
        File.Exists(Path.Combine(Folder, first.Id + ".yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(Folder, first.Id + ".json")).ShouldBeFalse();
    }

    [Fact]
    public async Task Reads_an_entry_the_sample_wrote()
    {
        const string json = """
            {"id":"wf-20261209-100000-abc123","title":"Discovery","description":"","created":"2026-12-09T10:00:00+00:00",
             "model":"m","handPassed":2,"handTotal":3,"seconds":1.5,"source":"discovery","verified":true,"notVerified":null,
             "current":false,"decisions":{"s":{"k":1}}}
            """;
        WriteEntry("wf-20261209-100000-abc123", "a: 1", json);
        File.WriteAllText(Path.Combine(Folder, "index.json"), """{"current":null,"imported":["x.yaml"],"anyway":true}""");
        var store = Store();

        var workflow = (await store.ListAsync(Ct)).Single();

        workflow.Revision.ShouldBe(1);
        workflow.Title.ShouldBe("Discovery");
        workflow.Data["model"]!.GetValue<string>().ShouldBe("m");
        workflow.Data["handPassed"]!.GetValue<int>().ShouldBe(2);
        workflow.Data["verified"]!.GetValue<bool>().ShouldBeTrue();
        workflow.Data.ContainsKey("notVerified").ShouldBeTrue();
        workflow.Data["notVerified"].ShouldBeNull();
        workflow.Data["decisions"]!["s"]!["k"]!.GetValue<int>().ShouldBe(1);

        (await store.UseAsync(workflow.Id, Ct)).ShouldBeTrue();

        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "index.json")))!;
        index["current"]!.GetValue<string>().ShouldBe(workflow.Id);
        index["imported"]![0]!.GetValue<string>().ShouldBe("x.yaml");
        index["anyway"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Update_with_yaml_keeps_the_current_one()
    {
        var store = Store();
        var saved = await store.SaveAsync("v1", "T", new JsonObject { ["verified"] = true }, Ct);
        await store.UseAsync(saved.Id, Ct);

        (await store.UpdateAsync(saved.Id, null, "v2", Ct)).ShouldBeTrue();
        var afterYaml = (await store.CurrentAsync(Ct))!.Value;
        afterYaml.Workflow.Id.ShouldBe(saved.Id);
        afterYaml.Workflow.Revision.ShouldBe(2);
        afterYaml.Yaml.ShouldBe("v2");

        (await store.UpdateAsync(saved.Id, w => { w.Data["verified"] = false; return w; }, "v3", Ct)).ShouldBeTrue();
        var afterChange = (await store.CurrentAsync(Ct))!.Value;
        afterChange.Workflow.Id.ShouldBe(saved.Id);
        afterChange.Workflow.Revision.ShouldBe(3);
        afterChange.Workflow.Data["verified"]!.GetValue<bool>().ShouldBeFalse();
        afterChange.Yaml.ShouldBe("v3");
    }

    [Fact]
    public async Task Update_with_yaml_writes_the_json_before_the_yaml()
    {
        var store = Store();
        var saved = await store.SaveAsync("old: yaml", "T", new JsonObject { ["verified"] = true }, Ct);
        var yamlFile = Path.Combine(Folder, saved.Id + ".yaml");

        // The store has no hook for a failure, so the test acts on the folder. On Windows an open reader that does not
        // share delete makes the last move onto the .yaml throw, while the history copy and the .json write still
        // work (FileShare.None would stop the copy, and the .json would stay unwritten). Elsewhere a folder named like
        // the temp file the .yaml is written beside stops that write.
        FileStream? reader = null;
        if (OperatingSystem.IsWindows())
            reader = new FileStream(yamlFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        else
            Directory.CreateDirectory(yamlFile + ".tmp");
        try
        {
            // Windows reports a move onto a file that is open without delete sharing as UnauthorizedAccessException (measured
            // on the first run), a failed write beside the file as an IOException; the store passes either on.
            var thrown = await Should.ThrowAsync<Exception>(() => store.UpdateAsync(saved.Id, w => { w.Data["verified"] = false; return w; }, "new: yaml", Ct));
            (thrown is IOException or UnauthorizedAccessException).ShouldBeTrue(thrown.ToString());
        }
        finally
        {
            reader?.Dispose();
        }

        var (workflow, yaml) = (await store.GetAsync(saved.Id, Ct))!.Value;
        workflow.Data["verified"]!.GetValue<bool>().ShouldBeFalse();
        yaml.ShouldBe("old: yaml");
    }

    [Fact]
    public async Task Delete_leaves_the_history_of_a_longer_id()
    {
        WriteEntry("a", "a1");
        WriteEntry("a-b", "ab1");
        var store = Store();
        (await store.UpdateAsync("a", null, "a2", Ct)).ShouldBeTrue();
        (await store.UpdateAsync("a-b", null, "ab2", Ct)).ShouldBeTrue();
        var history = Path.Combine(Folder, ".history");
        File.Exists(Path.Combine(history, "a-2.yaml")).ShouldBeTrue();

        (await store.DeleteAsync("a", Ct)).ShouldBeTrue();

        File.Exists(Path.Combine(history, "a-2.yaml")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(history, "a-b-2.yaml")).ShouldBe("ab1");
        (await store.GetAsync("a-b", Ct))!.Value.Yaml.ShouldBe("ab2");
    }

    [Fact]
    public async Task Parallel_updates_lose_nothing()
    {
        const int updates = 20;   // the matrix case: 20 updates at once, so revision 21 and 20 history files
        var saved = await Store().SaveAsync("v1", "T", new JsonObject { ["count"] = 0 }, Ct);

        await Task.WhenAll(Enumerable.Range(0, updates).Select(i => new FileWorkflowStore(Folder).UpdateAsync(
            saved.Id, w => { w.Data["count"] = w.Data["count"]!.GetValue<int>() + 1; return w; }, $"v{i + 2}", Ct)));

        var workflow = (await Store().GetAsync(saved.Id, Ct))!.Value.Workflow;
        workflow.Revision.ShouldBe(updates + 1);
        workflow.Data["count"]!.GetValue<int>().ShouldBe(updates);
        Directory.GetFiles(Path.Combine(Folder, ".history"), saved.Id + "-*.yaml").Length.ShouldBe(updates);
    }

    [Fact]
    public async Task Write_keeps_the_old_file_in_history()
    {
        var path = Path.Combine(_root, "flows", "triage.yaml");

        await VersionedFile.WriteAsync(path, "v1", "1.0.0", Ct);
        await VersionedFile.WriteAsync(path, "v2", "1.1.0", Ct);

        File.ReadAllText(path).ShouldBe("v2");
        File.ReadAllText(Path.Combine(_root, "flows", ".history", "triage-1.1.0.yaml")).ShouldBe("v1");
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    public async Task A_version_with_a_path_is_refused(string version)
    {
        var path = Path.Combine(_root, "flows", "triage.yaml");
        await VersionedFile.WriteAsync(path, "v1", "1.0.0", Ct);

        await Should.ThrowAsync<ArgumentException>(() => VersionedFile.WriteAsync(path, "v2", version, Ct));

        File.ReadAllText(path).ShouldBe("v1");
        AllFiles().Count(f => f.EndsWith(".yaml", StringComparison.Ordinal)).ShouldBe(1);
    }
}
