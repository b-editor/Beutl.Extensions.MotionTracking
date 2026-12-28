using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Extensibility;
using Beutl.Extensions.MotionTracking.Editing;
using Beutl.Extensions.MotionTracking.Properties;
using Beutl.Extensions.MotionTracking.Tracking;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.MotionTracking.Mcp;

/// <summary>
/// Lets AI agents track and apply motion through Beutl's MCP endpoint. The tools work on the "モーショントラッキング"
/// tab of the scene editor the call works in, so what an agent does shows in the tab, stays with the layout, and can be
/// adjusted by hand afterwards, and the other way round.
/// </summary>
[Export]
public sealed partial class MotionTrackingMcpToolExtension : McpToolExtension
{
    // How many separate runs of low confidence a result lists; the count covers the rest.
    private const int MaxLowConfidenceRanges = 20;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Beutl lists a tool as "<package ID>.<declared name>"; the handler still receives the declared name.
    private const string ListedPrefix = "Beutl.Extensions.MotionTracking.";

    private static readonly ILogger s_logger = Log.CreateLogger<MotionTrackingMcpToolExtension>();

    public override string Name => "Motion tracking MCP tools";

    public override string DisplayName => Strings.McpToolsName;

    public override string? Capabilities => "Tracks points in a video of the open scene and writes their motion to elements as keyframes, for following or stabilizing. Needs a Beutl editor: pass its instanceId.";

    public override IReadOnlyList<McpToolDefinition> Tools { get; } = CreateTools();

    public override async ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement args = call.Arguments;
            return call.Name switch
            {
                "motion_tracking_get_state" => GetState(call.EditorContext, args),
                "motion_tracking_set_source" => SetSource(call.EditorContext, args),
                "motion_tracking_find_features" => await FindFeatures(call.EditorContext, args, cancellationToken),
                "motion_tracking_set_tracker" => await SetTracker(call.EditorContext, args, cancellationToken),
                "motion_tracking_remove_tracker" => RemoveTracker(call.EditorContext, args),
                "motion_tracking_clear_samples" => ClearSamples(call.EditorContext, args),
                "motion_tracking_track" => await Track(call.EditorContext, args, cancellationToken),
                "motion_tracking_apply" => Apply(call.EditorContext, args),
                "motion_tracking_remove_applied" => RemoveApplied(call.EditorContext, args),
                _ => McpToolResult.Error($"Unknown motion tracking tool: {call.Name}"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ToolException ex)
        {
            return McpToolResult.Error(ex.Message);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Motion tracking MCP tool {Tool} failed", call.Name);
            return McpToolResult.Error(ex.Message);
        }
    }

    private static McpToolResult GetState(IEditorContext? editor, JsonElement args)
    {
        _ = GetScene(editor);
        if (editor!.FindToolTab<MotionTrackingTabViewModel>() is not { } tab)
        {
            return Json(new
            {
                isOpen = false,
                hint = $"The motion tracking tab is not open. Call {ListedPrefix}motion_tracking_set_source with the element to track.",
            });
        }

        bool includeSamples = GetBool(args, "includeSamples") ?? false;
        int step = Math.Max(GetInt(args, "sampleStep") ?? 1, 1);
        Guid[]? ids = GetGuids(args, "trackerIds");
        TrackerViewModel[] trackers = ids == null ? [.. tab.Trackers] : [.. ids.Select(id => FindTracker(tab, id))];
        return Json(DescribeTab(tab, trackers, includeSamples, step));
    }

    private static McpToolResult SetSource(IEditorContext? editor, JsonElement args)
    {
        Scene scene = GetScene(editor);
        Element element = FindPictureElement(scene, RequireGuid(args, "elementId"));
        MotionTrackingTabViewModel tab = MotionTrackingTabExtension.FindOrOpen(editor!)
            ?? throw new ToolException("The motion tracking tab could not be opened in this editor.");
        RequireIdle(tab);
        tab.SetSource(element);
        if (!ReferenceEquals(tab.Source.Value, element))
            throw new ToolException(tab.SourceMessage.Value ?? "The element could not be made the source.");

        return Json(DescribeTab(tab, [.. tab.Trackers], includeSamples: false, step: 1));
    }

    private static async Task<McpToolResult> FindFeatures(IEditorContext? editor, JsonElement args, CancellationToken cancellationToken)
    {
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireSource(tab);
        RequireIdle(tab);
        long frame = GetFrame(tab, args, "frame", fallbackToFirst: true);

        TrackerViewModel? selected = tab.SelectedTracker.Value;
        int defaultHalf = Math.Clamp(tab.SceneSize.Width / 120, 8, 64);
        int halfWidth = Math.Clamp(ToHalf(GetInt(args, "patternWidth")) ?? selected?.PatternHalfWidth.Value ?? defaultHalf, TrackerViewModel.MinPatternHalfSize, 256);
        int halfHeight = Math.Clamp(ToHalf(GetInt(args, "patternHeight")) ?? selected?.PatternHalfHeight.Value ?? defaultHalf, TrackerViewModel.MinPatternHalfSize, 256);
        int count = Math.Clamp(GetInt(args, "count") ?? 8, 1, 50);
        double minDistance = Math.Max(GetDouble(args, "minDistance") ?? 2 * Math.Max(halfWidth, halfHeight), 0);

        GrayImage luma = await tab.ReadLumaAsync(frame, cancellationToken);
        int left = 0, top = 0, right = luma.Width - 1, bottom = luma.Height - 1;
        if (args.TryGetProperty("region", out JsonElement region) && region.ValueKind == JsonValueKind.Object)
        {
            double x = region.GetProperty("x").GetDouble();
            double y = region.GetProperty("y").GetDouble();
            double width = region.GetProperty("width").GetDouble();
            double height = region.GetProperty("height").GetDouble();

            // Pixel centres are half a pixel into the scene's pixels.
            left = (int)Math.Ceiling(x - 0.5);
            top = (int)Math.Ceiling(y - 0.5);
            right = (int)Math.Floor(x + width - 0.5);
            bottom = (int)Math.Floor(y + height - 0.5);
        }

        List<FeatureCandidate> spots = await Task.Run(
            () => FeatureFinder.Find(luma, left, top, right, bottom, halfWidth, halfHeight, count, minDistance),
            cancellationToken);

        string? hint = spots.Count == 0
            ? "No spot in the region fits the pattern inside the frame. Use a larger region or a smaller pattern."
            : spots.All(spot => spot.Strength < FeatureFinder.Weak)
                ? "Every spot here is weak: the region is flat or has only straight edges. Try another region, another frame, or a larger pattern."
                : null;
        return Json(new
        {
            frame,
            patternWidth = halfWidth * 2,
            patternHeight = halfHeight * 2,
            spots = spots.Select(spot => new
            {
                x = spot.X + 0.5,
                y = spot.Y + 0.5,
                strength = MathF.Round(spot.Strength, 2),
                rating = FeatureFinder.Rate(spot.Strength),
            }).ToArray(),
            hint,
        });
    }

    private static async Task<McpToolResult> SetTracker(IEditorContext? editor, JsonElement args, CancellationToken cancellationToken)
    {
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireSource(tab);
        RequireIdle(tab);
        double? x = GetDouble(args, "x");
        double? y = GetDouble(args, "y");
        long? frame = args.TryGetProperty("frame", out _) ? GetFrame(tab, args, "frame", fallbackToFirst: false) : tab.CurrentFrame.Value;

        TrackerViewModel tracker;
        if (GetGuid(args, "trackerId") is { } id)
        {
            tracker = FindTracker(tab, id);
            if (x != null || y != null)
            {
                if (frame == null && tracker.Samples.Count > 0)
                    throw new ToolException("The playhead is outside the source element. Pass frame to say where the tracker goes.");

                TrackPose pose = tracker.PoseAt(frame ?? 0);
                tab.MoveTracker(tracker, x ?? pose.X, y ?? pose.Y, frame);
            }
        }
        else
        {
            tracker = tab.AddTracker(x, y);
        }

        if (GetString(args, "name") is { } name && !string.IsNullOrWhiteSpace(name))
            tracker.Name.Value = name.Trim();
        if (GetBool(args, "isActive") is { } isActive)
            tracker.IsActive.Value = isActive;
        if (GetBool(args, "trackRotationAndScale") is { } rotationAndScale)
            tracker.Model.Value = rotationAndScale ? TrackerMotionModel.PositionRotationScale : TrackerMotionModel.Position;
        if (GetBool(args, "updateTemplate") is { } updateTemplate)
            tracker.Template.Value = updateTemplate ? TrackerTemplateMode.Adaptive : TrackerTemplateMode.Fixed;
        if (GetDouble(args, "minConfidence") is { } confidence)
            tracker.MinConfidence.Value = (float)Math.Clamp(confidence, 0.3, 0.98);

        int? patternWidth = ToHalf(GetInt(args, "patternWidth"));
        int? patternHeight = ToHalf(GetInt(args, "patternHeight"));
        if (patternWidth != null || patternHeight != null)
            tab.SetPatternSize(tracker, patternWidth ?? tracker.PatternHalfWidth.Value, patternHeight ?? tracker.PatternHalfHeight.Value);

        int? searchWidth = ToHalf(GetInt(args, "searchWidth"));
        int? searchHeight = ToHalf(GetInt(args, "searchHeight"));
        if (searchWidth != null || searchHeight != null)
            tab.SetSearchSize(tracker, searchWidth ?? tracker.SearchHalfWidth.Value, searchHeight ?? tracker.SearchHalfHeight.Value);

        tab.SelectedTracker.Value = tracker;

        long measured = frame ?? tracker.Samples.FirstFrame ?? 0;
        TrackPose at = tracker.PoseAt(measured);
        int halfWidth = Math.Min(tracker.PatternHalfWidth.Value, 256);
        int halfHeight = Math.Min(tracker.PatternHalfHeight.Value, 256);

        // The tracker can be moved in the tab while the frame renders; report it as it was measured.
        object described = DescribeTracker(tracker, measured, includeSamples: false, step: 1);
        GrayImage luma = await tab.ReadLumaAsync(measured, cancellationToken);
        float strength = PatchTracker.MeasureFeature(luma, at.X - 0.5f, at.Y - 0.5f, halfWidth, halfHeight);
        return Json(new
        {
            tracker = described,
            featureStrength = new
            {
                frame = measured,
                value = MathF.Round(strength, 2),
                rating = FeatureFinder.Rate(strength),
                hint = strength < FeatureFinder.Weak
                    ? $"This spot is flat or on a straight edge, so the tracker may slide or get lost. Call {ListedPrefix}motion_tracking_find_features for better spots."
                    : null,
            },
        });
    }

    private static McpToolResult RemoveTracker(IEditorContext? editor, JsonElement args)
    {
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireIdle(tab);
        TrackerViewModel tracker = FindTracker(tab, RequireGuid(args, "trackerId"));
        tab.RemoveTracker(tracker);
        return Json(new { removed = tracker.Id, trackers = tab.Trackers.Select(item => item.Id).ToArray() });
    }

    private static McpToolResult ClearSamples(IEditorContext? editor, JsonElement args)
    {
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireIdle(tab);
        TrackerViewModel tracker = FindTracker(tab, RequireGuid(args, "trackerId"));
        ClearRange range = GetString(args, "range") switch
        {
            null or "all" => ClearRange.All,
            "before" => ClearRange.BeforeCurrentFrame,
            "after" => ClearRange.AfterCurrentFrame,
            var other => throw new ToolException($"Unknown range '{other}'. Use all, before or after."),
        };
        long frame = range == ClearRange.All && !args.TryGetProperty("frame", out _)
            ? tab.CurrentFrame.Value ?? 0
            : GetFrame(tab, args, "frame", fallbackToFirst: false);
        tab.ClearSamples(tracker, range, frame);
        return Json(new { tracker = DescribeTracker(tracker, frame, includeSamples: false, step: 1) });
    }

    private static async Task<McpToolResult> Track(IEditorContext? editor, JsonElement args, CancellationToken cancellationToken)
    {
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireSource(tab);
        RequireIdle(tab);

        Guid[]? ids = GetGuids(args, "trackerIds");
        TrackerViewModel[] trackers = ids == null
            ? [.. tab.Trackers.Where(tracker => tracker.IsActive.Value)]
            : [.. ids.Distinct().Select(id => FindTracker(tab, id))];
        if (trackers.Length == 0)
            throw new ToolException($"No tracker is active. Add one with {ListedPrefix}motion_tracking_set_tracker or pass trackerIds.");

        long from = GetFrame(tab, args, "fromFrame", fallbackToFirst: false);
        long to = args.TryGetProperty("toFrame", out _)
            ? GetFrame(tab, args, "toFrame", fallbackToFirst: false)
            : GetString(args, "direction") switch
            {
                null or "forward" => tab.FrameCount.Value - 1,
                "backward" => 0,
                var other => throw new ToolException($"Unknown direction '{other}'. Use forward or backward."),
            };
        if (from == to)
            throw new ToolException($"There is nothing to track from frame {from} to itself. The source has frames 0 to {tab.FrameCount.Value - 1}.");

        Task<TrackingReport> run = tab.TrackRange(trackers, from, to)
            ?? throw new ToolException(tab.Status.Value ?? "Tracking could not start.");

        TrackingReport report;
        using (cancellationToken.Register(() => Dispatcher.UIThread.Post(tab.Stop)))
            report = await run;

        if (report.Error != null)
            throw new ToolException($"Tracking failed at frame {report.Reached}: {report.Error}");

        int direction = to > from ? 1 : -1;
        return Json(new
        {
            fromFrame = from,
            toFrame = to,
            reachedFrame = report.Reached,
            stopped = report.WasStopped ? true : (bool?)null,
            message = report.Message,
            trackers = report.Trackers.Select((tracker, i) => DescribeRun(tracker, report, i, direction)).ToArray(),
        });
    }

    private static McpToolResult Apply(IEditorContext? editor, JsonElement args)
    {
        Scene scene = GetScene(editor);
        MotionTrackingTabViewModel tab = GetTab(editor);
        RequireSource(tab);
        RequireIdle(tab);

        MotionUse use = GetString(args, "mode") switch
        {
            null or "follow" => MotionUse.Follow,
            "lock" => MotionUse.Lock,
            "steady" => MotionUse.Steady,
            var other => throw new ToolException($"Unknown mode '{other}'. Use follow, lock or steady."),
        };
        if (GetGuid(args, "targetElementId") is { } targetId)
            tab.SetTarget(FindPictureElement(scene, targetId));
        if (use == MotionUse.Follow && tab.Target.Value == null)
            throw new ToolException("Pass targetElementId: the element to move along with the track.");

        KeyframeDensity? density = GetString(args, "keyframeDensity") switch
        {
            null => null,
            "everyFrame" => KeyframeDensity.EveryFrame,
            "precise" => KeyframeDensity.Precise,
            "few" => KeyframeDensity.Few,
            var other => throw new ToolException($"Unknown keyframeDensity '{other}'. Use everyFrame, precise or few."),
        };
        long reference = GetFrame(tab, args, "referenceFrame", fallbackToFirst: false);

        // The tab shows and keeps the settings an apply used, as when they are set by hand.
        tab.Use.Value = use;
        if (GetBool(args, "position") is { } position)
            tab.UsePosition.Value = position;
        if (GetBool(args, "rotation") is { } rotation)
            tab.UseRotation.Value = rotation;
        if (GetBool(args, "scale") is { } scale)
            tab.UseScale.Value = scale;
        if (GetInt(args, "smoothRadius") is { } smooth)
            tab.SmoothRadius.Value = Math.Clamp(smooth, 0, 120);
        if (density is { } value)
            tab.Density.Value = value;

        if (tab.Apply(reference) is not { } applied)
            throw new ToolException(tab.Status.Value ?? "The motion could not be applied.");

        Element element = (use == MotionUse.Follow ? tab.Target.Value : tab.Source.Value)!;
        return Json(new
        {
            elementId = element.Id.Value,
            mode = GetString(args, "mode") ?? "follow",
            referenceFrame = applied.ReferenceFrame,
            position = tab.UsePosition.Value,
            rotation = tab.UseRotation.Value,
            scale = tab.UseScale.Value,
            smoothRadius = tab.SmoothRadius.Value,
            keyframesWritten = applied.Keyframes,
            message = tab.Status.Value,
        });
    }

    private static McpToolResult RemoveApplied(IEditorContext? editor, JsonElement args)
    {
        Scene scene = GetScene(editor);
        Element element = FindElement(scene, RequireGuid(args, "elementId"));
        if (scene.IsElementLocked(element))
            throw new ToolException("The element is locked.");

        bool removed = TrackingKeyframes.Remove(element, editor!.GetService(typeof(HistoryManager)) as HistoryManager);
        return Json(new { elementId = element.Id.Value, removed });
    }

    private static object DescribeTab(MotionTrackingTabViewModel tab, TrackerViewModel[] trackers, bool includeSamples, int step)
    {
        Element? source = tab.Source.Value;
        Element? target = tab.Target.Value;
        Rational rate = tab.Rate;
        long? playhead = tab.CurrentFrame.Value;
        return new
        {
            isOpen = true,
            source = source == null
                ? null
                : new
                {
                    elementId = source.Id.Value,
                    name = tab.SourceName.Value,
                    startSeconds = source.Start.Value.ToSeconds(),
                    frameCount = tab.FrameCount.Value,
                },
            sourceMessage = tab.SourceMessage.Value,
            target = target == null ? null : new { elementId = target.Id.Value, name = tab.TargetName.Value },
            frameRate = new { numerator = rate.Numerator, denominator = rate.Denominator },
            sceneSize = new { width = tab.SceneSize.Width, height = tab.SceneSize.Height },
            playheadFrame = playhead,
            isTracking = tab.IsTracking.Value,
            status = tab.Status.Value,
            selectedTrackerId = tab.SelectedTracker.Value?.Id,
            trackers = trackers.Select(tracker => DescribeTracker(tracker, playhead, includeSamples, step)).ToArray(),
            apply = new
            {
                mode = tab.Use.Value switch { MotionUse.Lock => "lock", MotionUse.Steady => "steady", _ => "follow" },
                position = tab.UsePosition.Value,
                rotation = tab.UseRotation.Value,
                scale = tab.UseScale.Value,
                smoothRadius = tab.SmoothRadius.Value,
                keyframeDensity = tab.Density.Value switch
                {
                    KeyframeDensity.EveryFrame => "everyFrame",
                    KeyframeDensity.Few => "few",
                    _ => "precise",
                },
            },
        };
    }

    private static object DescribeTracker(TrackerViewModel tracker, long? frame, bool includeSamples, int step)
    {
        long at = frame ?? tracker.Samples.FirstFrame ?? 0;
        TrackPose pose = tracker.PoseAt(at);
        float low = LowConfidence(tracker);
        return new
        {
            trackerId = tracker.Id,
            name = tracker.Name.Value,
            isActive = tracker.IsActive.Value,
            pose = new
            {
                frame = tracker.Samples.Count > 0 ? at : (long?)null,
                isTracked = tracker.Samples.TryGet(at, out _),
                x = pose.X,
                y = pose.Y,
                rotation = Degrees(pose.Rotation),
                scale = pose.Scale,
            },
            patternWidth = tracker.PatternHalfWidth.Value * 2,
            patternHeight = tracker.PatternHalfHeight.Value * 2,
            searchWidth = tracker.SearchHalfWidth.Value * 2,
            searchHeight = tracker.SearchHalfHeight.Value * 2,
            trackRotationAndScale = tracker.Model.Value == TrackerMotionModel.PositionRotationScale,
            updateTemplate = tracker.Template.Value == TrackerTemplateMode.Adaptive,
            minConfidence = tracker.MinConfidence.Value,
            sampleCount = tracker.Samples.Count,
            firstFrame = tracker.Samples.FirstFrame,
            lastFrame = tracker.Samples.LastFrame,
            lowConfidenceFrameCount = tracker.Samples.Values.Count(sample => sample.Confidence < low),
            samples = includeSamples
                ? tracker.Samples.Frames
                    .Select((sampleFrame, i) => (Frame: sampleFrame, Sample: tracker.Samples.Values[i]))
                    .Where((_, i) => i % step == 0)
                    .Select(item => new
                    {
                        frame = item.Frame,
                        x = item.Sample.Pose.X,
                        y = item.Sample.Pose.Y,
                        rotation = Degrees(item.Sample.Pose.Rotation),
                        scale = item.Sample.Pose.Scale,
                        confidence = MathF.Round(item.Sample.Confidence, 3),
                    })
                    .ToArray()
                : null,
        };
    }

    private static object DescribeRun(TrackerViewModel tracker, TrackingReport report, int index, int direction)
    {
        long reached = report.TrackerReached[index];
        TrackSamples samples = report.Samples[index];
        string stop = report.Stops == null
            ? "stopped"
            : report.Stops[index] switch
            {
                TrackStatus.LowConfidence => "lostMatch",
                TrackStatus.OutOfFrame => "leftFrame",
                _ => "reachedEnd",
            };

        // The first frame is where the tracker was placed; what it found starts after it.
        float low = LowConfidence(tracker);
        var confidences = new List<float>();
        var lowRanges = new List<long[]>();
        int lowCount = 0;
        long? runStart = null;
        long previous = 0;
        for (long frame = report.Start + direction; direction > 0 ? frame <= reached : frame >= reached; frame += direction)
        {
            if (!samples.TryGet(frame, out TrackSample sample))
                continue;

            confidences.Add(sample.Confidence);
            if (sample.Confidence < low)
            {
                lowCount++;
                runStart ??= frame;
                previous = frame;
            }
            else if (runStart is { } open)
            {
                lowRanges.Add([Math.Min(open, previous), Math.Max(open, previous)]);
                runStart = null;
            }
        }

        if (runStart is { } last)
            lowRanges.Add([Math.Min(last, previous), Math.Max(last, previous)]);

        // Samples from an earlier run beyond where this one stopped are still there, and still applied.
        int older = samples.Frames.Count(frame => direction > 0 ? frame > reached && frame <= report.Last : frame < reached && frame >= report.Last);
        TrackPose pose = samples.Nearest(reached)?.Pose ?? tracker.Anchor;
        return new
        {
            trackerId = tracker.Id,
            name = tracker.Name.Value,
            stopReason = stop,
            lastFrame = reached,
            trackedFrames = confidences.Count,
            lastPose = new { x = pose.X, y = pose.Y, rotation = Degrees(pose.Rotation), scale = pose.Scale },
            minConfidence = confidences.Count == 0 ? (float?)null : MathF.Round(confidences.Min(), 3),
            meanConfidence = confidences.Count == 0 ? (float?)null : MathF.Round(confidences.Average(), 3),
            lowConfidenceThreshold = MathF.Round(low, 3),
            lowConfidenceFrameCount = lowCount,
            lowConfidenceRanges = lowRanges.Take(MaxLowConfidenceRanges).ToArray(),
            olderSamplesBeyondStop = older > 0 ? older : (int?)null,
        };
    }

    // Where the tab draws samples in red: close enough to the stopping point to be worth a look.
    private static float LowConfidence(TrackerViewModel tracker) => tracker.MinConfidence.Value + 0.1f;

    private static double Degrees(float radians) => Math.Round(radians * 180.0 / Math.PI, 3);

    private static int? ToHalf(int? size) => size is { } value ? (int)Math.Round(value / 2.0, MidpointRounding.AwayFromZero) : null;

    private static Scene GetScene(IEditorContext? editor)
    {
        // The installed MCP server runs these tools without an editor; only a call that names a running Beutl has one.
        if (editor == null)
            throw new ToolException("Motion tracking works on a scene open in the Beutl editor, and this call runs without an editor. Start Beutl, open a scene, and call the tool with the instanceId of that Beutl.");

        return editor.GetService(typeof(Scene)) as Scene
               ?? throw new ToolException("Open a scene in Beutl and select its editor tab.");
    }

    private static MotionTrackingTabViewModel GetTab(IEditorContext? editor)
    {
        _ = GetScene(editor);
        return editor!.FindToolTab<MotionTrackingTabViewModel>()
               ?? throw new ToolException($"The motion tracking tab is not open. Call {ListedPrefix}motion_tracking_set_source with the element to track.");
    }

    private static void RequireSource(MotionTrackingTabViewModel tab)
    {
        if (tab.Source.Value == null)
            throw new ToolException((tab.SourceMessage.Value ?? "There is no source element.") + $" Call {ListedPrefix}motion_tracking_set_source.");
    }

    private static void RequireIdle(MotionTrackingTabViewModel tab)
    {
        if (tab.IsTracking.Value)
            throw new ToolException("A track is running in the motion tracking tab. Wait for it to end, or stop it there.");
    }

    private static Element FindElement(Scene scene, Guid id)
        => scene.Children.FirstOrDefault(element => element.Id.Value == id)
           ?? throw new ToolException($"No element with id {id} is in the scene of the editor this call works in.");

    private static Element FindPictureElement(Scene scene, Guid id)
    {
        Element element = FindElement(scene, id);
        if (!element.Objects.OfType<Drawable>().Any())
            throw new ToolException($"Element {id} has nothing to draw. Use a video, image or other drawable element.");
        return element;
    }

    private static TrackerViewModel FindTracker(MotionTrackingTabViewModel tab, Guid id)
        => tab.Trackers.FirstOrDefault(tracker => tracker.Id == id)
           ?? throw new ToolException($"No tracker with id {id}. Call {ListedPrefix}motion_tracking_get_state for the trackers.");

    private static long GetFrame(MotionTrackingTabViewModel tab, JsonElement args, string name, bool fallbackToFirst)
    {
        long count = tab.FrameCount.Value;
        if (GetLong(args, name) is { } frame)
        {
            if (frame < 0 || frame >= count)
                throw new ToolException($"{name} {frame} is outside the source element, which has frames 0 to {count - 1}.");
            return frame;
        }

        if (tab.CurrentFrame.Value is { } playhead)
            return playhead;
        if (fallbackToFirst)
            return 0;

        throw new ToolException($"The playhead is outside the source element. Pass {name} (0 to {count - 1}).");
    }

    private static JsonElement? Get(JsonElement args, string name)
        => args.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static bool? GetBool(JsonElement args, string name) => Get(args, name)?.GetBoolean();

    private static int? GetInt(JsonElement args, string name) => Get(args, name)?.GetInt32();

    private static long? GetLong(JsonElement args, string name) => Get(args, name)?.GetInt64();

    private static double? GetDouble(JsonElement args, string name) => Get(args, name)?.GetDouble();

    private static string? GetString(JsonElement args, string name) => Get(args, name)?.GetString();

    private static Guid? GetGuid(JsonElement args, string name) => Get(args, name) is { } value ? ParseGuid(value, name) : null;

    private static Guid RequireGuid(JsonElement args, string name) => GetGuid(args, name) ?? throw new ToolException($"{name} is required.");

    private static Guid[]? GetGuids(JsonElement args, string name)
        => Get(args, name) is { ValueKind: JsonValueKind.Array } value ? [.. value.EnumerateArray().Select(item => ParseGuid(item, name))] : null;

    private static Guid ParseGuid(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out Guid id)
            ? id
            : throw new ToolException($"{name} must be a UUID.");

    private static McpToolResult Json<T>(T value) => McpToolResult.Json(JsonSerializer.SerializeToElement(value, s_json));

    /// <summary>A failure the agent can act on, reported as the tool's error message.</summary>
    private sealed class ToolException(string message) : Exception(message);
}
