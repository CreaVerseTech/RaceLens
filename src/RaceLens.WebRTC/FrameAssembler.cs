using System;
using System.Buffers.Binary;
using System.IO;
using RaceLens.Core;

namespace RaceLens.WebRTC;

/// <summary>
/// 手机端把一帧 JPEG 切片后经 DataChannel 发过来，这里按帧序号重组。
/// 头部 12 字节：magic(4) | seq(4) | chunkIndex(2) | chunkCount(2)，全部小端。
/// </summary>
public sealed class FrameAssembler
{
    private const uint Magic = 0x504A4C52; // "RLJP"
    private const int HeaderSize = 12;

    private uint _currentSeq = uint.MaxValue;
    private byte[]?[] _chunks = Array.Empty<byte[]?>();
    private int _expected;
    private int _received;
    private int _payloadBytes;

    public long DroppedFrames { get; private set; }

    /// <summary>返回完整 JPEG 时表示该帧已齐。</summary>
    public byte[]? Push(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= HeaderSize) return null;

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(packet);
        if (magic != Magic) return null;

        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(4));
        int index = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(8));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10));

        if (count <= 0 || count > 4096 || index < 0 || index >= count) return null;

        if (seq != _currentSeq)
        {
            if (_received > 0 && _received < _expected) DroppedFrames++;
            _currentSeq = seq;
            _chunks = new byte[]?[count];
            _expected = count;
            _received = 0;
            _payloadBytes = 0;
        }

        if (index >= _chunks.Length || _chunks[index] is not null) return null;

        var payload = packet.Slice(HeaderSize).ToArray();
        _chunks[index] = payload;
        _received++;
        _payloadBytes += payload.Length;

        if (_received < _expected) return null;

        var frame = new byte[_payloadBytes];
        int offset = 0;
        for (int i = 0; i < _chunks.Length; i++)
        {
            var chunk = _chunks[i] ?? Array.Empty<byte>();
            chunk.CopyTo(frame, offset);
            offset += chunk.Length;
        }

        _chunks = Array.Empty<byte[]?>();
        _received = 0;
        _expected = 0;
        return frame;
    }
}
