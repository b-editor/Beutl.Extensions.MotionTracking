using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Extensibility;

namespace Beutl.Extensions.MotionTracking.Mcp;

public sealed partial class MotionTrackingMcpToolExtension
{
    private const string Conventions =
        " Frames count from 0 at the start of the source element, whatever its place on the timeline. Positions are scene pixels from the top-left corner of the frame. Works on a scene open in the Beutl editor: without an editor (a call to the installed MCP server without instanceId) it answers with an error.";

    private const string TrackerSettings = """
        "name":{"type":"string","minLength":1},
        "isActive":{"type":"boolean","description":"Whether the tracker takes part in tracking and applying."},
        "patternWidth":{"type":"integer","minimum":6,"maximum":4088,"description":"Width in pixels of the pattern the tracker follows."},
        "patternHeight":{"type":"integer","minimum":6,"maximum":4088},
        "searchWidth":{"type":"integer","minimum":6,"maximum":4096,"description":"Width in pixels of the area searched in the next frame. Widen it for fast motion; it always holds the pattern."},
        "searchHeight":{"type":"integer","minimum":6,"maximum":4096},
        "trackRotationAndScale":{"type":"boolean","description":"Also follow the pattern's rotation and scale (default true). Off follows only the position."},
        "updateTemplate":{"type":"boolean","description":"Follow changes of appearance (default true). Off compares with the first look: no drift, but it stops when the look changes."},
        "minConfidence":{"type":"number","minimum":0.3,"maximum":0.98,"description":"Similarity to the pattern below which the tracker stops (default 0.75). Raise it when a lost tracker keeps moving; lower it when it stops too soon."}
        """;

    private static IReadOnlyList<McpToolDefinition> CreateTools() => Array.AsReadOnly<McpToolDefinition>(
    [
        new("motion_tracking_get_state",
            "Reads the motion tracking tab of the scene editor the call works in (in an Agent tab turn, the thread's own editor or else another open editor of its project; in any other call, the selected one): the source element, the trackers with their settings and how much they tracked, the apply settings and the last status. Does not open the tab." + Conventions,
            Input("""
                {"includeSamples":{"type":"boolean","default":false,"description":"Also return the tracked samples of each tracker."},
                 "sampleStep":{"type":"integer","minimum":1,"default":1,"description":"With includeSamples, return every n-th sample."},
                 "trackerIds":{"type":"array","items":{"type":"string","format":"uuid"},"description":"Only these trackers. Defaults to all."}}
                """, []))
        {
            Title = "Read motion tracking", ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_set_source",
            "Opens the motion tracking tab of the scene editor the call works in (in an Agent tab turn, the thread's own editor or else another open editor of its project; in any other call, the selected one) if needed and makes an element with a picture (video, image, shape...) the one to track. Tracks are positions in the frames of one element, so choosing another element clears every tracker's samples; the same element keeps them. A tab with no trackers gets one in the middle of the frame." + Conventions,
            Input("""
                {"elementId":{"type":"string","format":"uuid"}}
                """, ["elementId"]))
        {
            Title = "Choose the element to track", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_find_features",
            "Finds the spots of a source frame that trackers hold on to best (corners and texture, not flat areas or straight edges), strongest first. Place trackers on 'good' spots; 'weak' ones slide or get lost. Renders the source element alone, as the trackers see it." + Conventions,
            Input("""
                {"frame":{"type":"integer","minimum":0,"description":"Defaults to the playhead's frame, or 0 when it is outside the source."},
                 "region":{"type":"object","description":"Where the spots may be. Defaults to the whole frame.","properties":{
                   "x":{"type":"number"},"y":{"type":"number"},"width":{"type":"number","exclusiveMinimum":0},"height":{"type":"number","exclusiveMinimum":0}},
                   "required":["x","y","width","height"],"additionalProperties":false},
                 "patternWidth":{"type":"integer","minimum":6,"maximum":512,"description":"Defaults to the selected tracker's."},
                 "patternHeight":{"type":"integer","minimum":6,"maximum":512},
                 "count":{"type":"integer","minimum":1,"maximum":50,"default":8},
                 "minDistance":{"type":"number","minimum":0,"description":"Least distance in pixels between spots. Defaults to the larger pattern side."}}
                """, []))
        {
            Title = "Find spots to track", ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_set_tracker",
            "Adds a tracker (omit trackerId) or changes one. x and y place it at a frame: on a tracker without samples that is where tracking starts; on one with samples it sets a hand-placed sample there, the correction to track on from. Returns the tracker and how good its spot is (featureStrength: weak, fair or good)." + Conventions,
            Input("""
                {"trackerId":{"type":"string","format":"uuid","description":"Omit to add a tracker. A new one takes the selected tracker's settings."},
                 "frame":{"type":"integer","minimum":0,"description":"The frame x and y are in. Defaults to the playhead's frame."},
                 "x":{"type":"number"},"y":{"type":"number"},
                """ + TrackerSettings + "}", []))
        {
            Title = "Add or change a tracker", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = false
        },
        new("motion_tracking_remove_tracker",
            "Removes a tracker and its samples from the motion tracking tab. Keyframes already applied stay.",
            Input("""
                {"trackerId":{"type":"string","format":"uuid"}}
                """, ["trackerId"]))
        {
            Title = "Remove a tracker", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_clear_samples",
            "Clears a tracker's tracked samples: all of them, or those before or after a frame. The tracker stays where it was in that frame." + Conventions,
            Input("""
                {"trackerId":{"type":"string","format":"uuid"},
                 "range":{"type":"string","enum":["all","before","after"],"default":"all"},
                 "frame":{"type":"integer","minimum":0,"description":"Defaults to the playhead's frame."}}
                """, ["trackerId"]))
        {
            Title = "Clear tracked samples", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_track",
            "Tracks the active trackers (or trackerIds) from one frame to another, each from where it is in the first frame, and waits until it ends. Samples already in the range are overwritten. A tracker stops when the match drops below its minConfidence or the pattern leaves the frame; samples before that stay. Cancelling the call stops the run and keeps what was found. Returns per tracker why it stopped, its confidence and the frames with low confidence, which are worth checking with render_still. The playhead moves to the last tracked frame." + Conventions,
            Input("""
                {"fromFrame":{"type":"integer","minimum":0,"description":"Defaults to the playhead's frame."},
                 "toFrame":{"type":"integer","minimum":0,"description":"Defaults to the last frame going forward, or 0 going backward."},
                 "direction":{"type":"string","enum":["forward","backward"],"default":"forward","description":"Used when toFrame is omitted."},
                 "trackerIds":{"type":"array","items":{"type":"string","format":"uuid"},"minItems":1,"description":"Defaults to the active trackers."}}
                """, []))
        {
            Title = "Track", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = false
        },
        new("motion_tracking_apply",
            "Writes the tracked motion of the active trackers as ordinary keyframes, as one Undo step. 'follow' makes targetElementId move along with what was tracked, staying as placed now at referenceFrame. 'lock' moves the source element against the motion, so the tracked point stays where it was at referenceFrame. 'steady' removes only the shake from the source element and keeps camera moves. Two or more trackers give rotation and scale. Applying again replaces the keyframes of the earlier apply. Stabilizing shows gaps at the edges; scale the element up slightly to hide them." + Conventions,
            Input("""
                {"mode":{"type":"string","enum":["follow","lock","steady"],"default":"follow"},
                 "targetElementId":{"type":"string","format":"uuid","description":"The element to move with mode follow. Defaults to the tab's target."},
                 "referenceFrame":{"type":"integer","minimum":0,"description":"Defaults to the playhead's frame."},
                 "position":{"type":"boolean","description":"Apply the position. Defaults to the tab's setting (on)."},
                 "rotation":{"type":"boolean","description":"Apply the rotation. Defaults to the tab's setting (off)."},
                 "scale":{"type":"boolean","description":"Apply the scale. Defaults to the tab's setting (off)."},
                 "smoothRadius":{"type":"integer","minimum":0,"maximum":120,"description":"Frames on each side averaged into the motion; with steady, how much of the motion counts as shake."},
                 "keyframeDensity":{"type":"string","enum":["everyFrame","precise","few"],"description":"precise stays within 0.1 px, few within 0.5 px with keyframes easy to edit."}}
                """, []))
        {
            Title = "Apply the motion", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
        new("motion_tracking_remove_applied",
            "Removes the keyframes motion tracking wrote to an element, as one Undo step. Other animations and transforms of the element stay.",
            Input("""
                {"elementId":{"type":"string","format":"uuid"}}
                """, ["elementId"]))
        {
            Title = "Remove applied motion", ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
    ]);

    private static JsonElement Input(string properties, string[] required)
    {
        JsonObject fields = JsonNode.Parse(properties)!.AsObject();
        return JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = fields, required, additionalProperties = false
        });
    }
}
