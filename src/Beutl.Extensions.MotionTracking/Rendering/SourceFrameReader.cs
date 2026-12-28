using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Extensions.MotionTracking.Editing;
using Beutl.Extensions.MotionTracking.Properties;
using Beutl.Extensions.MotionTracking.Tracking;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Extensions.MotionTracking.Rendering;

/// <summary>What a reader is opened from: a copy of the scene taken on the thread that owns it.</summary>
/// <param name="References">The other items of the project, such as scenes, that the source shows or follows.</param>
internal sealed record SourceCapture(
    CapturedItem Scene,
    IReadOnlyList<CapturedItem> References,
    Project Project,
    Guid SourceId,
    MediaTime Start,
    Rational Rate,
    FontManager Fonts,
    DecoderRegistry Decoders);

/// <summary>A copy of an item of the project, and the item itself, which only the thread that owns it may use.</summary>
internal sealed record CapturedItem(ProjectItem Original, JsonObject Json, Uri? Uri);

/// <summary>
/// Renders the frames of one element alone, the way it appears in the scene. It works on a detached copy of the
/// scene, so edits made during tracking cannot reach it, and objects placed on top of the video, such as the one
/// that is to follow the track, stay out of what the trackers see. Frames are counted from the start of the element.
/// </summary>
internal sealed partial class SourceFrameReader : ITrackingFrameSource, IDisposable
{
    private const long BackwardBufferBytes = 256 * 1024 * 1024;
    private const int MaxBackwardFrames = 32;
    private const int RetainedTargetReleaseInterval = 30;

    private readonly Scene _scene;
    private readonly MediaTime _start;
    private readonly Rational _rate;
    private readonly FontManager _fonts;
    private readonly DecoderRegistry _decoders;
    private readonly PixelSize _size;
    private SceneRenderer? _renderer;
    private int _renderedFrames;

    private SourceFrameReader(Scene scene, MediaTime start, Rational rate, FontManager fonts, DecoderRegistry decoders)
    {
        _scene = scene;
        _start = start;
        _rate = rate;
        _fonts = fonts;
        _decoders = decoders;
        _size = scene.FrameSize.Value;
    }

    public int BackwardBufferFrames
        => (int)Math.Clamp(BackwardBufferBytes / Math.Max(_size.Width * _size.Height * 4L, 1), 2, MaxBackwardFrames);

    /// <summary>Reads what the copy is made from. Call on the thread that owns the scene.</summary>
    public static SourceCapture Capture(Scene scene, Element source, Rational rate, FontManager fonts, DecoderRegistry decoders)
    {
        // A project of its own gives the copy the same variables, apart from the open project. The scene keeps its own
        // frame rate and audio settings.
        var project = new Project();
        if (scene.FindHierarchicalParent<Project>() is { } original)
        {
            foreach ((string key, string value) in original.Variables.Value)
                project.Variables.Value[key] = value;
        }

        CapturedItem[] references = [.. FindReferences(scene, source).Select(CaptureItem)];
        return new SourceCapture(CaptureItem(scene), references, project, source.Id.Value, source.Start.Value, rate, fonts, decoders);
    }

    private static CapturedItem CaptureItem(ProjectItem item)
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(item, new CoreSerializerOptions
        {
            BaseUri = item.Uri,
            Mode = CoreSerializationMode.EmbedReferencedObjects,
        });
        return new CapturedItem(item, json, item.Uri);
    }

    // The other items of the project that the source reaches, directly or through further objects. Its expressions, such
    // as the reference to the scene it shows, look their objects up by id in the project they are in, so the copy's
    // project needs these too.
    private static List<ProjectItem> FindReferences(Scene scene, Element source)
    {
        var items = new List<ProjectItem>();
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance) { scene, source };
        var stack = new Stack<IHierarchical>();
        stack.Push(source);
        while (stack.TryPop(out IHierarchical? current))
        {
            foreach (IHierarchical target in FindExpressionTargets(current))
            {
                if (visited.Add(target))
                    stack.Push(target);
                if (target.FindHierarchicalParent<ProjectItem>(includeSelf: true) is { } item
                    && !ReferenceEquals(item, scene) && !items.Contains(item))
                {
                    items.Add(item);
                    if (visited.Add(item))
                        stack.Push(item);
                }
            }

            foreach (IHierarchical child in current.HierarchicalChildren)
            {
                if (visited.Add(child))
                    stack.Push(child);
            }
        }

        return items;
    }

    // Whatever kind an expression is, it names other objects by their ids, which its text holds.
    private static IEnumerable<IHierarchical> FindExpressionTargets(IHierarchical holder)
    {
        if (holder is not EngineObject obj)
            yield break;

        foreach (IExpressionProperty property in obj.Properties.OfType<IExpressionProperty>())
        {
            if (property.Expression is not { } expression)
                continue;

            foreach (Match match in GuidPattern().Matches(expression.ExpressionString))
            {
                // Like Beutl, in the holder's own scene first: a copied scene can hold the same ids again.
                Guid id = Guid.Parse(match.ValueSpan);
                if ((obj.FindHierarchicalParent<ProjectItem>()?.FindById(id) ?? obj.FindHierarchicalParent<Project>()?.FindById(id))
                    is IHierarchical target)
                {
                    yield return target;
                }
            }
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    /// <summary>Builds the copy and a renderer for it. It takes over the capture, and can run on any thread.</summary>
    public static SourceFrameReader Open(SourceCapture capture)
    {
        foreach (CapturedItem reference in capture.References)
            capture.Project.Items.Add(CopyItem(reference));
        var scene = (Scene)CopyItem(capture.Scene);
        capture.Project.Items.Add(scene);

        // An application of its own keeps the copy's expressions from reaching the open project.
        _ = new BeutlApplication { Projects = { capture.Project } };

        Isolate(scene, capture.SourceId);
        return new SourceFrameReader(scene, capture.Start, capture.Rate, capture.Fonts, capture.Decoders);
    }

    private static ProjectItem CopyItem(CapturedItem item)
    {
        if (item.Uri is { } uri)
            item.Json["Uri"] = uri.ToString();

        var copy = (ProjectItem)CoreSerializer.DeserializeFromJsonObject(item.Json, item.Original.GetType(), new CoreSerializerOptions
        {
            BaseUri = item.Uri,
            Mode = CoreSerializationMode.Read | CoreSerializationMode.EmbedReferencedObjects,
            PreserveUnchangedValues = true,
        });
        copy.Uri ??= item.Uri;
        return copy;
    }

    // Leaves only the source in the copy, fully visible and without the motion earlier tracking results applied to it.
    private static void Isolate(Scene scene, Guid sourceId)
    {
        bool found = false;
        foreach (Element element in scene.Children)
        {
            if (element.Id.Value != sourceId)
            {
                element.IsEnabled.Value = false;
                continue;
            }

            found = true;
            element.IsEnabled.Value = true;
            element.IsVisibleInOutput.Value = true;
            element.MatteMode.Value = MatteMode.None;
            element.EnterTransition.Value = null;
            element.ExitTransition.Value = null;
            foreach (Drawable drawable in element.Objects.OfType<Drawable>())
            {
                if (TrackingKeyframes.FindGroup(drawable) is { } group)
                    group.IsEnabled.Value = false;
            }
        }

        if (!found)
            throw new InvalidOperationException(Strings.SourceNotInScene);

        foreach (TimelineLayer layer in scene.Layers)
        {
            layer.IsVideoMuted.Value = false;
            layer.IsSolo.Value = false;
        }
    }

    public async ValueTask<ITrackingFrame> ReadAsync(long frame, CancellationToken cancellationToken)
    {
        MediaTime time = _start + MediaTime.FromFrames(frame, _rate);
        using Bitmap snapshot = await RenderThread.Dispatcher
            .InvokeAsync(() => Render(time, cancellationToken), ct: cancellationToken)
            .ConfigureAwait(false);

        // Luma of the gamma-encoded picture: differences in dark areas count for as much as they appear to.
        return new BitmapFrame(snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb));
    }

    private Bitmap Render(MediaTime time, CancellationToken cancellationToken)
    {
        // Video opens only through the editor's decoders.
        _renderer ??= ExportRendererFactory.Create(_scene, _fonts, decoders: _decoders);
        CompositionFrame frame = _renderer.Compositor.EvaluateGraphics(time, _rate, cancellationToken);
        _renderer.Render(frame);
        Bitmap snapshot = _renderer.Snapshot();
        if (++_renderedFrames % RetainedTargetReleaseInterval == 0)
            _renderer.ReleaseRetainedRenderTargets();
        return snapshot;
    }

    public void Dispose()
    {
        SceneRenderer? renderer = _renderer;
        _renderer = null;
        if (renderer == null)
            return;

        // What it holds belongs to the render thread, and nothing here should wait for a frame to finish.
        if (RenderThread.Dispatcher.HasShutdownStarted)
            renderer.Dispose();
        else
            RenderThread.Dispatcher.Dispatch(renderer.Dispose);
    }

    private sealed class BitmapFrame(Bitmap bitmap) : ITrackingFrame
    {
        public int Width => bitmap.Width;

        public int Height => bitmap.Height;

        public void LoadInto(ImagePyramid pyramid) => pyramid.LoadBgra(bitmap.GetPixelSpan(), bitmap.RowBytes);

        public void CopyBgra(byte[] destination)
        {
            int rowBytes = bitmap.Width * 4;
            for (int y = 0; y < bitmap.Height; y++)
                bitmap.GetRow(y)[..rowBytes].CopyTo(destination.AsSpan(y * rowBytes, rowBytes));
        }

        public void Dispose() => bitmap.Dispose();
    }
}
