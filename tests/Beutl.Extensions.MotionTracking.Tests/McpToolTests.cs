using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Extensibility;
using Beutl.Extensions.MotionTracking.Editing;
using Beutl.Extensions.MotionTracking.Mcp;
using Beutl.Extensions.MotionTracking.Properties;
using Beutl.Extensions.MotionTracking.Tracking;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.MotionTracking.Tests;

// Drives the tab the way an agent does, through the tools Beutl's MCP endpoint lists.
public class McpToolTests
{
    private const float CenterX = EditorFixture.Width / 2f;
    private const float CenterY = EditorFixture.Height / 2f;

    private static readonly MotionTrackingMcpToolExtension s_tools = new();

    private static async Task<JsonElement> Call(EditorFixture f, string name, object? args = null)
    {
        McpToolResult result = await Invoke(f, name, args);
        string text = ((McpTextContent)result.Content.Single()).Text;
        Assert.That(result.IsError, Is.False, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> CallFailing(EditorFixture f, string name, object? args = null)
    {
        McpToolResult result = await Invoke(f, name, args);
        string text = ((McpTextContent)result.Content.Single()).Text;
        Assert.That(result.IsError, Is.True, text);
        return text;
    }

    private static ValueTask<McpToolResult> Invoke(EditorFixture f, string name, object? args)
    {
        JsonElement arguments = JsonSerializer.SerializeToElement(args ?? new { });
        return s_tools.InvokeAsync(new McpToolCall(name, arguments, f.Context, new NoServices()), CancellationToken.None);
    }

    private static MotionTrackingTabViewModel TabOf(EditorFixture f) => f.Context.OpenedTabs.OfType<MotionTrackingTabViewModel>().Single();

    [Test]
    public void EveryToolHasAPrefixedNameAndAnObjectSchema()
    {
        string[] names = [.. s_tools.Tools.Select(tool => tool.Name)];
        Assert.That(names, Is.Unique);
        Assert.That(names, Has.All.StartWith("motion_tracking_"));
        foreach (McpToolDefinition tool in s_tools.Tools)
        {
            Assert.That(tool.InputSchema.GetProperty("additionalProperties").GetBoolean(), Is.False, tool.Name);
            Assert.That(tool.InputSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.False, tool.Name);
            Assert.That(tool.ReadOnlyHint, Is.Not.Null, tool.Name);
        }
    }

    // The installed MCP server runs the tools with no editor, off the UI thread.
    [Test]
    public async Task EveryToolAnswersWithAnErrorWhenThereIsNoEditor()
    {
        foreach (McpToolDefinition tool in s_tools.Tools)
        {
            McpToolResult result = await Task.Run(() => s_tools.InvokeAsync(
                new McpToolCall(tool.Name, JsonSerializer.SerializeToElement(new { }), null, new NoServices()),
                CancellationToken.None).AsTask());

            Assert.That(result.IsError, Is.True, tool.Name);
            Assert.That(((McpTextContent)result.Content.Single()).Text, Does.Contain("instanceId"), tool.Name);
        }

        Assert.That(s_tools.Capabilities, Is.Not.Empty);
    }

    [AvaloniaTest]
    public async Task TheStateSaysWhenTheTabIsNotOpen()
    {
        using var f = new EditorFixture();

        JsonElement state = await Call(f, "motion_tracking_get_state");

        Assert.That(state.GetProperty("isOpen").GetBoolean(), Is.False);
        Assert.That(f.Context.OpenedTabs, Is.Empty, "Reading opens nothing.");
        Assert.That(await CallFailing(f, "motion_tracking_track"), Does.Contain("motion_tracking_set_source"));
    }

    [AvaloniaTest]
    public async Task ChoosingTheSourceOpensTheTab()
    {
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 20, startFrame: 10);

        JsonElement state = await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        MotionTrackingTabViewModel tab = TabOf(f);
        Assert.That(tab.Source.Value, Is.SameAs(source));
        Assert.That(state.GetProperty("source").GetProperty("elementId").GetGuid(), Is.EqualTo(source.Id.Value));
        Assert.That(state.GetProperty("source").GetProperty("frameCount").GetInt64(), Is.EqualTo(21));
        Assert.That(state.GetProperty("source").GetProperty("startSeconds").GetDouble(), Is.EqualTo(10 / 30.0).Within(1e-9));
        Assert.That(state.GetProperty("trackers").GetArrayLength(), Is.EqualTo(1), "A first tracker is placed in the middle.");

        // Asking again finds the same tab.
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });
        Assert.That(f.Context.OpenedTabs, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ElementsWithoutAPictureAreRefused()
    {
        using var f = new EditorFixture();

        string unknown = await CallFailing(f, "motion_tracking_set_source", new { elementId = Guid.NewGuid() });
        Assert.That(unknown, Does.Contain("No element"));

        var empty = new Element { Length = { Value = EditorFixture.Frame(10) } };
        f.Scene.AddChild(empty, ElementOverlapHandling.Auto, true);
        Assert.That(await CallFailing(f, "motion_tracking_set_source", new { elementId = empty.Id.Value }), Does.Contain("nothing to draw"));
    }

    [AvaloniaTest]
    public async Task FoundSpotsAreStrongAndApart()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 10);
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        JsonElement result = await Call(f, "motion_tracking_find_features", new
        {
            frame = 0,
            region = new { x = 100, y = 50, width = 300, height = 200 },
            patternWidth = 20,
            patternHeight = 20,
            count = 5,
        });

        JsonElement[] spots = [.. result.GetProperty("spots").EnumerateArray()];
        Assert.That(spots, Has.Length.EqualTo(5));
        GrayImage luma = await TabOf(f).ReadLumaAsync(0, CancellationToken.None);
        float previous = float.MaxValue;
        foreach (JsonElement spot in spots)
        {
            double x = spot.GetProperty("x").GetDouble();
            double y = spot.GetProperty("y").GetDouble();
            float strength = spot.GetProperty("strength").GetSingle();
            Assert.That(x, Is.InRange(100, 400));
            Assert.That(y, Is.InRange(50, 250));
            Assert.That(strength, Is.LessThanOrEqualTo(previous), "Strongest first.");
            Assert.That(strength, Is.EqualTo(PatchTracker.MeasureFeature(luma, (float)x - 0.5f, (float)y - 0.5f, 10, 10)).Within(0.01f + strength * 1e-3f));
            previous = strength;
        }

        for (int i = 0; i < spots.Length; i++)
        {
            for (int j = i + 1; j < spots.Length; j++)
            {
                double dx = spots[i].GetProperty("x").GetDouble() - spots[j].GetProperty("x").GetDouble();
                double dy = spots[i].GetProperty("y").GetDouble() - spots[j].GetProperty("y").GetDouble();
                Assert.That(Math.Sqrt(dx * dx + dy * dy), Is.GreaterThanOrEqualTo(20));
            }
        }
    }

    [Test]
    public void AFlatImageHasOnlyWeakSpots()
    {
        var image = new GrayImage(64, 64);
        Array.Fill(image.Pixels, 128f);

        List<FeatureCandidate> spots = FeatureFinder.Find(image, 0, 0, 63, 63, 5, 5, 3, 10);

        Assert.That(spots, Has.Count.EqualTo(3));
        Assert.That(spots, Has.All.Matches<FeatureCandidate>(spot => spot.Strength < FeatureFinder.Weak));
    }

    [Test]
    public void TheCornerOfASquareIsTheBestSpot()
    {
        var image = new GrayImage(80, 80);
        for (int y = 30; y < 80; y++)
        {
            for (int x = 30; x < 80; x++)
                image.Pixels[y * 80 + x] = 255;
        }

        FeatureCandidate best = FeatureFinder.Find(image, 0, 0, 79, 79, 4, 4, 1, 8).Single();

        // The pattern holds the corner, with as much of both edges as it can.
        Assert.That(best.X, Is.InRange(30, 34));
        Assert.That(best.Y, Is.InRange(30, 34));
        Assert.That(best.Strength, Is.EqualTo(PatchTracker.MeasureFeature(image, best.X, best.Y, 4, 4)).Within(0.1).Percent);
    }

    [AvaloniaTest]
    public async Task AnAgentTracksAndApplies()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(2, -1, 30);
        Element target = f.AddMarker(EditorFixture.Frame(40));
        JsonElement state = await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });
        Guid trackerId = state.GetProperty("trackers")[0].GetProperty("trackerId").GetGuid();

        JsonElement placed = await Call(f, "motion_tracking_set_tracker", new
        {
            trackerId,
            frame = 0,
            x = CenterX,
            y = CenterY,
            patternWidth = 24,
            patternHeight = 24,
        });
        Assert.That(placed.GetProperty("tracker").GetProperty("patternWidth").GetInt32(), Is.EqualTo(24));
        Assert.That(placed.GetProperty("featureStrength").GetProperty("rating").GetString(), Is.Not.EqualTo("weak"));

        JsonElement run = await Call(f, "motion_tracking_track", new { fromFrame = 0 });

        Assert.That(run.GetProperty("toFrame").GetInt64(), Is.EqualTo(30));
        Assert.That(run.GetProperty("reachedFrame").GetInt64(), Is.EqualTo(30), run.GetProperty("message").GetString());
        JsonElement tracked = run.GetProperty("trackers")[0];
        Assert.That(tracked.GetProperty("stopReason").GetString(), Is.EqualTo("reachedEnd"));
        Assert.That(tracked.GetProperty("trackedFrames").GetInt32(), Is.EqualTo(30));
        Assert.That(tracked.GetProperty("lastPose").GetProperty("x").GetDouble(), Is.EqualTo(CenterX + 60).Within(0.25));
        Assert.That(tracked.GetProperty("minConfidence").GetDouble(), Is.GreaterThan(0.9));
        Assert.That(tracked.GetProperty("lowConfidenceFrameCount").GetInt32(), Is.Zero);

        int before = f.History.UndoCount;
        JsonElement applied = await Call(f, "motion_tracking_apply", new { mode = "follow", targetElementId = target.Id.Value, referenceFrame = 10 });

        Assert.That(applied.GetProperty("elementId").GetGuid(), Is.EqualTo(target.Id.Value));
        Assert.That(applied.GetProperty("keyframesWritten").GetInt32(), Is.GreaterThan(0));
        Assert.That(f.History.UndoCount, Is.EqualTo(before + 1), "One step to undo.");
        Drawable marker = target.Objects.OfType<Drawable>().Single();
        Assert.That(TrackingKeyframes.FindGroup(marker), Is.Not.Null);

        source.IsEnabled.Value = false;
        foreach ((long frame, double x, double y) in new (long, double, double)[] { (0, -20, 10), (10, 0, 0), (30, 40, -20) })
        {
            using Bitmap rendered = HeadlessScene.Render(f.Scene, EditorFixture.Frame(frame));
            (double X, double Y)? found = HeadlessScene.FindBright(rendered);
            Assert.That(found, Is.Not.Null);
            Assert.That(found!.Value.X, Is.EqualTo(CenterX + x).Within(0.6), $"x at frame {frame}");
            Assert.That(found!.Value.Y, Is.EqualTo(CenterY + y).Within(0.6), $"y at frame {frame}");
        }

        JsonElement removed = await Call(f, "motion_tracking_remove_applied", new { elementId = target.Id.Value });
        Assert.That(removed.GetProperty("removed").GetBoolean(), Is.True);
        Assert.That(TrackingKeyframes.FindGroup(marker), Is.Null);
    }

    [AvaloniaTest]
    public async Task ARunIsReportedInTheFrameRateItRanIn()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(2, 0, 10);
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        Task<JsonElement> running = Call(f, "motion_tracking_track", new { fromFrame = 0 });
        Assert.That(TabOf(f).IsTracking.Value, Is.True);
        f.Scene.FrameRate.Value = new Rational(60);
        JsonElement run = await running;

        // The samples are at every other frame by now, but frame 10 is still the last one of the run.
        Assert.That(TabOf(f).Trackers.Single().Samples.LastFrame, Is.EqualTo(20));
        JsonElement tracked = run.GetProperty("trackers")[0];
        Assert.That(tracked.GetProperty("lastFrame").GetInt64(), Is.EqualTo(10));
        Assert.That(tracked.GetProperty("trackedFrames").GetInt32(), Is.EqualTo(10));
        Assert.That(tracked.GetProperty("lastPose").GetProperty("x").GetDouble(), Is.EqualTo(CenterX + 20).Within(0.25));
        Assert.That(tracked.TryGetProperty("olderSamplesBeyondStop", out _), Is.False);
    }

    [AvaloniaTest]
    public async Task TrackersAreAddedChangedAndRemovedById()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 10);
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        JsonElement added = await Call(f, "motion_tracking_set_tracker", new
        {
            x = 100,
            y = 80,
            name = "corner",
            trackRotationAndScale = false,
            updateTemplate = false,
            minConfidence = 0.6,
            searchWidth = 120,
        });
        JsonElement tracker = added.GetProperty("tracker");
        Guid id = tracker.GetProperty("trackerId").GetGuid();
        Assert.That(tracker.GetProperty("name").GetString(), Is.EqualTo("corner"));
        Assert.That(tracker.GetProperty("pose").GetProperty("x").GetDouble(), Is.EqualTo(100));
        Assert.That(tracker.GetProperty("trackRotationAndScale").GetBoolean(), Is.False);
        Assert.That(tracker.GetProperty("updateTemplate").GetBoolean(), Is.False);
        Assert.That(tracker.GetProperty("minConfidence").GetDouble(), Is.EqualTo(0.6).Within(1e-6));
        Assert.That(tracker.GetProperty("searchWidth").GetInt32(), Is.EqualTo(120));
        Assert.That(TabOf(f).SelectedTracker.Value!.Id, Is.EqualTo(id));

        JsonElement state = await Call(f, "motion_tracking_get_state", new { trackerIds = new[] { id } });
        Assert.That(state.GetProperty("trackers").GetArrayLength(), Is.EqualTo(1));

        JsonElement removed = await Call(f, "motion_tracking_remove_tracker", new { trackerId = id });
        Assert.That(removed.GetProperty("trackers").EnumerateArray().Select(item => item.GetGuid()), Has.No.Member(id));
        Assert.That(await CallFailing(f, "motion_tracking_remove_tracker", new { trackerId = id }), Does.Contain("No tracker"));
    }

    [AvaloniaTest]
    public async Task ACorrectionAtAFrameIsWhatTrackingContinuesFrom()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 20);
        JsonElement state = await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });
        Guid id = state.GetProperty("trackers")[0].GetProperty("trackerId").GetGuid();
        await Call(f, "motion_tracking_set_tracker", new { trackerId = id, frame = 0, x = CenterX, y = CenterY });
        await Call(f, "motion_tracking_track", new { fromFrame = 0, toFrame = 10 });

        // Moved 5 pixels to the right at frame 10, it carries on from there.
        await Call(f, "motion_tracking_set_tracker", new { trackerId = id, frame = 10, x = CenterX + 15 });
        JsonElement run = await Call(f, "motion_tracking_track", new { fromFrame = 10, toFrame = 20 });

        TrackerViewModel tracker = TabOf(f).Trackers.Single();
        Assert.That(tracker.PoseAt(10).X, Is.EqualTo(CenterX + 15));
        Assert.That(tracker.PoseAt(20).X, Is.EqualTo(CenterX + 25).Within(0.3f));
        Assert.That(run.GetProperty("trackers")[0].GetProperty("lastFrame").GetInt64(), Is.EqualTo(20));

        JsonElement cleared = await Call(f, "motion_tracking_clear_samples", new { trackerId = id, range = "after", frame = 15 });
        Assert.That(cleared.GetProperty("tracker").GetProperty("lastFrame").GetInt64(), Is.EqualTo(15));
    }

    [AvaloniaTest]
    public async Task TheLargestPatternLeavesRoomForTheSearchArea()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 10);
        JsonElement state = await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });
        Guid id = state.GetProperty("trackers")[0].GetProperty("trackerId").GetGuid();

        JsonElement changed = await Call(f, "motion_tracking_set_tracker", new { trackerId = id, patternWidth = 4096, patternHeight = 4096 });

        JsonElement tracker = changed.GetProperty("tracker");
        Assert.That(tracker.GetProperty("patternWidth").GetInt32(), Is.EqualTo(4088));
        Assert.That(tracker.GetProperty("searchWidth").GetInt32(), Is.EqualTo(4096));
    }

    [AvaloniaTest]
    public async Task TheReportedReferenceFrameIsTheOneTheKeyframesKeep()
    {
        HeadlessScene.EnsureAvailable();
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 30);
        Element target = f.AddMarker(EditorFixture.Frame(40));
        JsonElement state = await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });
        Guid id = state.GetProperty("trackers")[0].GetProperty("trackerId").GetGuid();
        await Call(f, "motion_tracking_set_tracker", new { trackerId = id, frame = 20, x = CenterX + 20, y = CenterY });
        await Call(f, "motion_tracking_track", new { fromFrame = 20, toFrame = 30 });

        // Frame 10 has no sample, so the motion is anchored at the nearest frame that has one.
        JsonElement applied = await Call(f, "motion_tracking_apply", new { mode = "follow", targetElementId = target.Id.Value, referenceFrame = 10 });

        Assert.That(applied.GetProperty("referenceFrame").GetInt64(), Is.EqualTo(20));
    }

    [AvaloniaTest]
    public async Task FramesOutsideTheSourceAreRefused()
    {
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 10, startFrame: 30);
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        Assert.That(await CallFailing(f, "motion_tracking_track", new { fromFrame = 11 }), Does.Contain("frames 0 to 10"));
        Assert.That(await CallFailing(f, "motion_tracking_track"), Does.Contain("playhead is outside"));
        Assert.That(await CallFailing(f, "motion_tracking_track", new { fromFrame = 3, toFrame = 3 }), Does.Contain("nothing to track"));
        Assert.That(await CallFailing(f, "motion_tracking_apply", new { mode = "follow", referenceFrame = 0 }), Does.Contain("targetElementId"));
    }

    [AvaloniaTest]
    public async Task ApplyingBeforeTrackingSaysWhy()
    {
        using var f = new EditorFixture();
        Element source = f.AddMovingPicture(1, 0, 10);
        await Call(f, "motion_tracking_set_source", new { elementId = source.Id.Value });

        string error = await CallFailing(f, "motion_tracking_apply", new { mode = "steady", referenceFrame = 0 });

        Assert.That(error, Does.Contain(Strings.NoTrackedSamplesMessage));
    }

    private sealed class NoServices : IEditorContextServices
    {
        public IExtensionProvider ExtensionProvider => throw new NotSupportedException();

        public bool TryGetService<T>([NotNullWhen(true)] out T? service)
            where T : class
        {
            service = null;
            return false;
        }
    }
}
