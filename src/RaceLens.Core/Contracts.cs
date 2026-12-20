using System;

namespace RaceLens.Core;

/// <summary>棋盘格坐标，Row 0 在顶部（远离出口一侧），Col 0 在左侧。</summary>
public readonly record struct CellPos(int Row, int Col);

/// <summary>单格状态。FaceDownBlack 必须与 Empty 区分：黑面朝上不是空位。</summary>
public enum CellState : byte
{
    Unknown = 0,
    Empty = 1,
    FaceUp = 2,
    FaceDownBlack = 3,
}

public enum TileKind : byte
{
    Unknown = 0,
    OneByOne = 1,
    OneByTwo = 2,
    TwoByOne = 3,
    TwoByTwo = 4,
}

public readonly record struct CellObservation(CellPos Cell, CellState State, float Confidence, float Cx, float Cy);

public sealed record TileInfo(int TileId, CellPos Origin, int Rows, int Cols, TileKind Kind, float Confidence);

public sealed record BoardSnapshot(
    long FrameSequence,
    long TimestampTicks,
    CellState[,] Cells,
    bool Calibrated,
    int ValidCellCount,
    bool ExitOccupied,
    bool Solved);

/// <summary>解码后的一帧：BGRA8, top-down, stride = Width * 4。</summary>
public readonly record struct FrameMeta(int Width, int Height, int Stride, long Sequence, long TimestampTicks)
{
    public int ByteCount => Stride * Height;
}

public enum VideoSourceState : byte
{
    Idle = 0,
    Connecting = 1,
    Streaming = 2,
    Disconnected = 3,
    Error = 4,
}

/// <summary>只暴露最新一帧。调用方拿到的是拷贝，不共享任何原生内存。</summary>
public interface IVideoFrameSource
{
    long LatestSequence { get; }
    bool TryCopyLatest(Span<byte> destination, out FrameMeta meta, bool ignoreConsumed = false);
    event Action<VideoSourceState>? StateChanged;
    string? LastError { get; }
}

public interface IBoardAnalyzer
{
    /// <summary>同一帧序号只分析一次；未变化时返回 null。</summary>
    BoardSnapshot? Analyze(ReadOnlySpan<byte> bgra, in FrameMeta meta);

    /// <summary>用一张空盘照片标定每格基准色，显著提高占用判定准确度。可跳过。</summary>
    bool CalibrateEmptyBoard(ReadOnlySpan<byte> bgra, in FrameMeta meta);

    bool IsCalibrated { get; }
    void Reset();
}

public enum RacePhase : byte
{
    Idle = 0,
    /// <summary>已出题，等玩家按题摆盘；识别到摆好就开表。</summary>
    Arming = 1,
    Running = 2,
    Paused = 3,
    Stopped = 4,
}

public sealed record CalibrationResult(bool Ok, float ResidualPx, string? Hint);
