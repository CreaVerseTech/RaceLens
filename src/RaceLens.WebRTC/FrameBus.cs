using System;
using System.Threading;
using RaceLens.Core;

namespace RaceLens.WebRTC;

/// <summary>
/// 单槽 latest-wins 帧交换。生产者覆盖，消费者永远拿最新帧。
/// 不做队列：网络抖动时堆积是延迟累积的根源。
/// </summary>
public sealed class FrameBus : IVideoFrameSource
{
    private readonly object _gate = new();
    private byte[] _current = Array.Empty<byte>();
    private FrameMeta _meta;
    private long _published;
    private long _consumed = -1;

    public long LatestSequence
    {
        get { lock (_gate) { return _meta.Sequence; } }
    }

    public string? LastError { get; private set; }

    public event Action<VideoSourceState>? StateChanged;

    public void Publish(byte[] bgra, int width, int height)
    {
        FrameMeta meta;
        lock (_gate)
        {
            _published++;
            _current = bgra;
            _meta = new FrameMeta(width, height, width * 4, _published, System.Diagnostics.Stopwatch.GetTimestamp());
            meta = _meta;
        }
    }

    /// <param name="ignoreConsumed">
    /// 同一帧默认只交付一次，避免 UI 与识别线程重复拷贝。
    /// 标定这类「临时插队取当前帧」的调用要传 true，否则会被识别线程抢先消费掉。
    /// </param>
    public bool TryCopyLatest(Span<byte> destination, out FrameMeta meta, bool ignoreConsumed = false)
    {
        lock (_gate)
        {
            meta = _meta;
            if (_current.Length == 0 || destination.Length < _current.Length) return false;
            if (!ignoreConsumed && _meta.Sequence == _consumed) return false;

            _current.CopyTo(destination);

            // 旁观式取帧（ignoreConsumed）只读不占，否则 UI 刷新会把识别线程饿死。
            if (!ignoreConsumed) _consumed = _meta.Sequence;

            return true;
        }
    }

    public void ReportState(VideoSourceState state, string? error = null)
    {
        if (error is not null) LastError = error;
        StateChanged?.Invoke(state);
    }
}
