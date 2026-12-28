using Beutl.Media;

namespace Beutl.Extensions.MotionTracking.Tracking;

/// <summary>A tracked pose in a frame and how well it matched. A pose placed by hand has a confidence of 1.</summary>
public readonly record struct TrackSample(TrackPose Pose, float Confidence);

/// <summary>A tracker's samples in frame order, by frame counted from the start of the source element.</summary>
public sealed class TrackSamples
{
    private readonly SortedList<long, TrackSample> _samples = [];

    // The samples that a change of the frame rate put on a frame, in time order, with the times they were taken at. Only
    // the last of them is the frame's sample, but the next change moves them all from their own times, so that undoing a
    // change puts each one back where it was.
    private readonly Dictionary<long, (MediaTime Time, TrackSample Sample)[]> _moved = [];

    public int Count => _samples.Count;

    public IList<long> Frames => _samples.Keys;

    public IList<TrackSample> Values => _samples.Values;

    public long? FirstFrame => _samples.Count > 0 ? _samples.Keys[0] : null;

    public long? LastFrame => _samples.Count > 0 ? _samples.Keys[^1] : null;

    public bool TryGet(long frame, out TrackSample sample) => _samples.TryGetValue(frame, out sample);

    public void Set(long frame, TrackSample sample)
    {
        _moved.Remove(frame);
        _samples[frame] = sample;
    }

    public void Clear()
    {
        _moved.Clear();
        _samples.Clear();
    }

    /// <summary>The samples as they are now, which later changes do not reach.</summary>
    public TrackSamples Copy()
    {
        var copy = new TrackSamples();
        foreach ((long frame, TrackSample sample) in _samples)
            copy._samples.Add(frame, sample);
        foreach ((long frame, (MediaTime, TrackSample)[] moved) in _moved)
            copy._moved.Add(frame, moved);
        return copy;
    }

    /// <summary>Moves the samples from the frames of one frame rate to those of another that show the same times.</summary>
    public void Remap(Rational from, Rational to)
    {
        (MediaTime Time, TrackSample Sample)[] samples =
        [
            .. _samples.SelectMany(pair => _moved.TryGetValue(pair.Key, out (MediaTime, TrackSample)[]? moved)
                ? moved
                : [(MediaTime.FromFrames(pair.Key, from), pair.Value)]),
        ];
        Clear();
        foreach (IGrouping<long, (MediaTime Time, TrackSample Sample)> frame in
                 samples.GroupBy(sample => sample.Time.ToFrame(to, MidpointRounding.AwayFromZero)))
        {
            _moved.Add(frame.Key, [.. frame]);
            _samples.Add(frame.Key, frame.Last().Sample);
        }
    }

    /// <summary>Removes the samples between two frames, inclusive.</summary>
    public void RemoveRange(long first, long last)
    {
        for (int i = _samples.Count - 1; i >= 0; i--)
        {
            long frame = _samples.Keys[i];
            if (frame < first)
                break;
            if (frame <= last)
            {
                _moved.Remove(frame);
                _samples.RemoveAt(i);
            }
        }
    }

    /// <summary>The sample nearest to a frame, or null when there are none.</summary>
    public TrackSample? Nearest(long frame)
    {
        if (_samples.Count == 0)
            return null;

        int index = LowerBound(frame);
        if (index >= _samples.Count)
            return _samples.Values[^1];
        if (index == 0 || _samples.Keys[index] == frame)
            return _samples.Values[index];

        long after = _samples.Keys[index] - frame;
        long before = frame - _samples.Keys[index - 1];
        return _samples.Values[before <= after ? index - 1 : index];
    }

    public IReadOnlyDictionary<long, TrackPose> ToPoses()
    {
        var poses = new Dictionary<long, TrackPose>(_samples.Count);
        foreach (KeyValuePair<long, TrackSample> pair in _samples)
            poses[pair.Key] = pair.Value.Pose;
        return poses;
    }

    private int LowerBound(long frame)
    {
        IList<long> keys = _samples.Keys;
        int low = 0;
        int high = keys.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (keys[middle] < frame)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }
}
