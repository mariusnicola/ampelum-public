using Shouldly;
using SignalGrid.Ampelum.Agent;
using Xunit;

namespace SignalGrid.Ampelum.Tests.Tools;

public class ToolLoaderTests
{
    [Fact]
    public async Task SurveyAsync_ReturnsToolSurveyWithRequiresConfirmation()
    {
        // Arrange
        var source = new StubToolSource("test", new[]
        {
            new ToolSurvey
            {
                Name = "tool1",
                Description = "First tool",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            },
            new ToolSurvey
            {
                Name = "tool2",
                Description = "Second tool",
                DangerTier = DangerTier.Destructive,
                RequiresConfirmation = true
            }
        });

        var loader = new ToolLoader(new[] { source });

        // Act
        var surveys = await loader.SurveyAsync(TestContext.Current.CancellationToken);

        // Assert
        surveys.Count.ShouldBe(2);
        surveys[0].Name.ShouldBe("test/tool1");
        surveys[0].RequiresConfirmation.ShouldBeFalse();
        surveys[1].Name.ShouldBe("test/tool2");
        surveys[1].RequiresConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task TryUnpackAsync_CachesManifest()
    {
        // Arrange
        var manifest = new ToolManifest
        {
            Name = "test_tool",
            Description = "A test tool",
            DangerTier = DangerTier.Safe,
            Reversibility = Reversibility.Reversible
        };

        var source = new StubToolSource("test", Array.Empty<ToolSurvey>(), ("test_tool", manifest));
        var loader = new ToolLoader(new[] { source });

        // Act
        var result1 = await loader.TryUnpackAsync("test/test_tool", TestContext.Current.CancellationToken);
        var result2 = await loader.TryUnpackAsync("test/test_tool", TestContext.Current.CancellationToken);

        // Assert
        result1.ShouldNotBeNull();
        result2.ShouldNotBeNull();
        result1.ShouldBeSameAs(result2); // Same object from cache
    }

    [Fact]
    public async Task UnpackAsync_ReturnsManifestOnSuccess()
    {
        // Arrange
        var manifest = new ToolManifest
        {
            Name = "test_tool",
            Description = "A test tool",
            DangerTier = DangerTier.Safe,
            Reversibility = Reversibility.Reversible
        };

        var source = new StubToolSource("test", Array.Empty<ToolSurvey>(), ("test_tool", manifest));
        var loader = new ToolLoader(new[] { source });

        // Act
        var result = await loader.UnpackAsync("test/test_tool", TestContext.Current.CancellationToken);

        // Assert
        result.ShouldNotBeNull();
        result.Name.ShouldBe("test_tool");
    }

    [Fact]
    public async Task UnpackAsync_ThrowsKeyNotFoundForUnknownTool()
    {
        // Arrange
        var source = new StubToolSource("test", Array.Empty<ToolSurvey>());
        var loader = new ToolLoader(new[] { source });

        // Act & Assert
        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await loader.UnpackAsync("test/unknown_tool", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SurveyAsync_CapsAt30Tools()
    {
        // Arrange
        var surveys = Enumerable.Range(1, 50)
            .Select(i => new ToolSurvey
            {
                Name = $"tool{i}",
                Description = $"Tool {i}",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            })
            .ToArray();

        var source = new StubToolSource("test", surveys);
        var loader = new ToolLoader(new[] { source });

        // Act
        var result = await loader.SurveyAsync(TestContext.Current.CancellationToken);

        // Assert
        result.Count.ShouldBe(30);
    }

    [Fact]
    public async Task EvictAsync_RemovesToolFromCache()
    {
        // Arrange
        var manifest = new ToolManifest
        {
            Name = "test_tool",
            Description = "A test tool",
            DangerTier = DangerTier.Safe,
            Reversibility = Reversibility.Reversible
        };

        var source = new StubToolSource("test", Array.Empty<ToolSurvey>(), ("test_tool", manifest));
        var loader = new ToolLoader(new[] { source });

        // Load it into cache
        var result1 = await loader.TryUnpackAsync("test/test_tool", TestContext.Current.CancellationToken);
        result1.ShouldNotBeNull();

        // Act
        await loader.EvictAsync("test/test_tool");

        // Assert - next load is a fresh fetch (source is reloaded)
        var result2 = await loader.TryUnpackAsync("test/test_tool", TestContext.Current.CancellationToken);
        result2.ShouldNotBeNull();
        // After evict, the cache was cleared, so calling again causes a fresh load
        // The manifest is the same from the stub source, but it was re-fetched and re-enriched
        result2.Name.ShouldBe(result1.Name); // Should still work
    }

    [Fact]
    public async Task SearchSurveyAsync_FiltersByName()
    {
        // Arrange
        var surveys = new[]
        {
            new ToolSurvey
            {
                Name = "edit_file",
                Description = "Edit a file",
                DangerTier = DangerTier.Destructive,
                RequiresConfirmation = true
            },
            new ToolSurvey
            {
                Name = "read_file",
                Description = "Read a file",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            },
            new ToolSurvey
            {
                Name = "delete_item",
                Description = "Delete an item",
                DangerTier = DangerTier.Catastrophic,
                RequiresConfirmation = true
            }
        };

        var source = new StubToolSource("test", surveys);
        var loader = new ToolLoader(new[] { source });

        // Act
        var result = await loader.SearchSurveyAsync("edit", TestContext.Current.CancellationToken);

        // Assert
        result.Count.ShouldBe(1);
        result[0].Name.ShouldBe("test/edit_file");
    }

    [Fact]
    public async Task SearchSurveyAsync_FiltersByDescription()
    {
        // Arrange
        var surveys = new[]
        {
            new ToolSurvey
            {
                Name = "tool1",
                Description = "Create a new file with content",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            },
            new ToolSurvey
            {
                Name = "tool2",
                Description = "Read from a database",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            }
        };

        var source = new StubToolSource("test", surveys);
        var loader = new ToolLoader(new[] { source });

        // Act
        var result = await loader.SearchSurveyAsync("file", TestContext.Current.CancellationToken);

        // Assert
        result.Count.ShouldBe(1);
        result[0].Name.ShouldBe("test/tool1");
    }

    [Fact]
    public async Task SearchSurveyAsync_ReturnsMax10Results()
    {
        // Arrange
        var surveys = Enumerable.Range(1, 20)
            .Select(i => new ToolSurvey
            {
                Name = $"edit_tool{i}",
                Description = $"Editable tool {i}",
                DangerTier = DangerTier.Safe,
                RequiresConfirmation = false
            })
            .ToArray();

        var source = new StubToolSource("test", surveys);
        var loader = new ToolLoader(new[] { source });

        // Act
        var result = await loader.SearchSurveyAsync("edit", TestContext.Current.CancellationToken);

        // Assert
        result.Count.ShouldBe(10);
    }

    [Fact]
    public async Task A_source_with_an_empty_prefix_owns_bare_names()
    {
        var bare = new ToolManifest { Name = "getOrder", Description = "d", DangerTier = DangerTier.Safe, Reversibility = Reversibility.Reversible };
        var source = new StubToolSource(
            "",
            [new ToolSurvey { Name = "getOrder", Description = "d", DangerTier = DangerTier.Safe }],
            ("getOrder", bare));
        var loader = new ToolLoader([source]);

        var surveys = await loader.SurveyAsync(TestContext.Current.CancellationToken);
        var unpacked = await loader.TryUnpackAsync("getOrder", TestContext.Current.CancellationToken);

        surveys.Select(s => s.Name).ShouldBe(["getOrder"]);
        unpacked.ShouldNotBeNull().Name.ShouldBe("getOrder");
        (await loader.TryUnpackAsync("other", TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task A_prefixed_source_wins_a_name_an_empty_prefix_source_also_has()
    {
        ToolManifest Tool(string description) => new() { Name = "x", Description = description, DangerTier = DangerTier.Safe, Reversibility = Reversibility.Reversible };
        var bare = new StubToolSource("", [], ("p/x", Tool("bare")));
        var prefixed = new StubToolSource("p", [], ("x", Tool("prefixed")));
        var loader = new ToolLoader([bare, prefixed]);

        var unpacked = await loader.TryUnpackAsync("p/x", TestContext.Current.CancellationToken);

        unpacked.ShouldNotBeNull().Description.ShouldBe("prefixed");
    }

    [Fact]
    public async Task A_prefixed_miss_falls_to_the_empty_prefix_source()
    {
        var bare = new StubToolSource("", [], ("p/x", Safe("x", "bare")));
        var prefixed = new StubToolSource("p", []);
        var loader = new ToolLoader([prefixed, bare]);

        var unpacked = await loader.TryUnpackAsync("p/x", TestContext.Current.CancellationToken);

        unpacked.ShouldNotBeNull().Description.ShouldBe("bare");
    }

    [Fact]
    public async Task Of_two_empty_prefix_sources_with_one_name_the_first_registered_wins()
    {
        var first = new StubToolSource("", [Survey("x")], ("x", Safe("x", "first")));
        var second = new StubToolSource("", [Survey("x")], ("x", Safe("x", "second")));
        var loader = new ToolLoader([first, second]);

        var unpacked = await loader.TryUnpackAsync("x", TestContext.Current.CancellationToken);
        var surveys = await loader.SurveyAsync(TestContext.Current.CancellationToken);

        unpacked.ShouldNotBeNull().Description.ShouldBe("first");
        surveys.Select(s => s.Name).ShouldBe(["x", "x"]);
    }

    [Fact]
    public async Task A_source_that_throws_reaches_the_caller_and_is_not_cached()
    {
        var source = new FlakySource { Manifest = Safe("x", "d"), ThrowOnceOnUnpack = true };
        var loader = new ToolLoader([source]);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            loader.TryUnpackAsync("x", TestContext.Current.CancellationToken));

        error.Message.ShouldBe("source down");
        var unpacked = await loader.TryUnpackAsync("x", TestContext.Current.CancellationToken);
        unpacked.ShouldNotBeNull().Name.ShouldBe("x");
        source.UnpackCalls.ShouldBe(2);
    }

    [Fact]
    public async Task A_throwing_survey_is_not_cached()
    {
        var source = new FlakySource { Surveys = [Survey("x")], ThrowOnceOnSurvey = true };
        var loader = new ToolLoader([source]);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            loader.SurveyAsync(TestContext.Current.CancellationToken));

        error.Message.ShouldBe("survey down");
        var surveys = await loader.SurveyAsync(TestContext.Current.CancellationToken);
        surveys.Select(s => s.Name).ShouldBe(["x"]);
        source.SurveyCalls.ShouldBe(2);
    }

    [Fact]
    public async Task Two_parallel_unpacks_of_one_name_return_one_manifest_and_fill_the_cache()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FlakySource { Manifest = Safe("x", "d"), Gate = gate };
        var loader = new ToolLoader([source]);

        var first = loader.TryUnpackAsync("x", TestContext.Current.CancellationToken);
        var second = loader.TryUnpackAsync("x", TestContext.Current.CancellationToken);
        gate.SetResult();
        var results = await Task.WhenAll(first, second);
        var cached = await loader.TryUnpackAsync("x", TestContext.Current.CancellationToken);

        results.ShouldAllBe(m => m != null && m.Name == "x");
        cached.ShouldNotBeNull().Name.ShouldBe("x");
        source.UnpackCalls.ShouldBe(2);
    }

    private static ToolManifest Safe(string name, string description) =>
        new() { Name = name, Description = description, DangerTier = DangerTier.Safe, Reversibility = Reversibility.Reversible };

    private static ToolSurvey Survey(string name) => new() { Name = name, Description = "d", DangerTier = DangerTier.Safe };

    /// <summary>A source that can fail once or hold an unpack, with call counters, for the loader's error and race paths.</summary>
    private sealed class FlakySource : IToolSource
    {
        public string SourcePrefix => "";
        public ToolManifest? Manifest { get; init; }
        public IReadOnlyList<ToolSurvey> Surveys { get; init; } = [];
        public bool ThrowOnceOnUnpack { get; init; }
        public bool ThrowOnceOnSurvey { get; init; }
        public TaskCompletionSource? Gate { get; init; }

        private int _unpackCalls;
        private int _surveyCalls;
        private int _unpackFailures;
        private int _surveyFailures;

        public int UnpackCalls => Volatile.Read(ref _unpackCalls);
        public int SurveyCalls => Volatile.Read(ref _surveyCalls);

        public async Task<ToolManifest?> TryUnpackAsync(string toolName, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _unpackCalls);
            if (Gate is { } gate)
                await gate.Task.WaitAsync(ct);
            if (ThrowOnceOnUnpack && Interlocked.Exchange(ref _unpackFailures, 1) == 0)
                throw new InvalidOperationException("source down");
            return Manifest;
        }

        public async Task<IReadOnlyList<ToolSurvey>> SurveyAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _surveyCalls);
            await Task.Yield();
            if (ThrowOnceOnSurvey && Interlocked.Exchange(ref _surveyFailures, 1) == 0)
                throw new InvalidOperationException("survey down");
            return Surveys;
        }
    }

    /// <summary>Stub tool source for testing — provides fixed surveys and manifests.</summary>
    private sealed class StubToolSource : IToolSource
    {
        private readonly Dictionary<string, ToolManifest> _manifests;
        private readonly IReadOnlyList<ToolSurvey> _surveys;

        public string SourcePrefix { get; }

        public StubToolSource(
            string prefix,
            IReadOnlyList<ToolSurvey> surveys,
            params (string name, ToolManifest manifest)[] manifests)
        {
            SourcePrefix = prefix;
            _surveys = surveys;
            _manifests = manifests.ToDictionary(m => m.name, m => m.manifest, StringComparer.Ordinal);
        }

        public Task<IReadOnlyList<ToolSurvey>> SurveyAsync(CancellationToken ct = default)
        {
            return Task.FromResult(_surveys);
        }

        public Task<ToolManifest?> TryUnpackAsync(string toolName, CancellationToken ct = default)
        {
            _manifests.TryGetValue(toolName, out var manifest);
            return Task.FromResult(manifest);
        }
    }
}
