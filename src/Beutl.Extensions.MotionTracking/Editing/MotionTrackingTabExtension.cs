using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Extensibility;
using Beutl.Extensions.MotionTracking.Properties;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Extensions.MotionTracking.Editing;

[Export]
public sealed class MotionTrackingTabExtension : ToolTabExtension
{
    // The instance the host loaded, so a tab opened from code counts as the same tool as one the host restores.
    private static MotionTrackingTabExtension? s_loaded;

    public override string Name => "Motion tracking";

    public override string DisplayName => Strings.MotionTracking;

    public override string? Header => Strings.MotionTracking;

    public override bool CanMultiple => false;

    // The zoom of the frame and what is open in the panel survive switching tabs.
    public override bool ReuseContentAcrossActivation => true;

    // It shows the frames and places trackers on them, so it needs the room the preview has, next to which it opens.
    public override DockAnchor DefaultAnchor => DockAnchor.Player;

    public override void Load(IExtensionContext context)
    {
        base.Load(context);
        s_loaded = this;
    }

    public override void Unload(IExtensionContext context)
    {
        if (ReferenceEquals(s_loaded, this))
            s_loaded = null;
        base.Unload(context);
    }

    /// <summary>The open "モーショントラッキング" tab of an editor, or a new one opened there; null when it cannot be opened.</summary>
    public static MotionTrackingTabViewModel? FindOrOpen(IEditorContext editorContext)
    {
        if (editorContext.FindToolTab<MotionTrackingTabViewModel>() is { } existing)
            return existing;

        MotionTrackingTabExtension extension = s_loaded ?? new MotionTrackingTabExtension();
        if (!extension.TryCreateContext(editorContext, out IToolContext? context))
            return null;

        if (editorContext.OpenToolTab(context))
            return (MotionTrackingTabViewModel)context;

        context.Dispose();
        return null;
    }

    public override FAIconSource? GetIcon() => new FluentIconSource { Icon = Icon.Target };

    public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
    {
        control = new MotionTrackingTabView();
        return true;
    }

    public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
    {
        context = new MotionTrackingTabViewModel(this, editorContext);
        return true;
    }
}
