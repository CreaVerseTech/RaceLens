namespace RaceLens.Core;

/// <summary>一关的初始摆法。Layout 是 20 个字符，行优先 4 列 × 5 行。</summary>
/// <remarks>
/// 字符含义：0 空；1 曹操(2×2)；2..6 长条(1×2 或 2×1)，同一块用同一字符；7 兵(1×1)。
/// </remarks>
public sealed record RaceLevel(int Index, string Layout)
{
    public bool IsOccupied(int cell) => cell >= 0 && cell < 20 && Layout[cell] != '0';

    public int TileCode(int cell) => cell >= 0 && cell < 20 ? Layout[cell] - '0' : 0;
}

/// <summary>levels.csv：每行 <c>关卡,布局</c>，关卡从 1 连续编号。</summary>
public sealed class LevelLibrary
{
    public static LevelLibrary Empty { get; } = new();

    private readonly List<RaceLevel> _levels = new();

    public IReadOnlyList<RaceLevel> Levels => _levels;

    public int Count => _levels.Count;

    public bool IsEmpty => _levels.Count == 0;

    public RaceLevel? Get(int index) =>
        index >= 0 && index < _levels.Count ? _levels[index] : null;

    /// <summary>读取题库；文件缺失或格式错的行直接跳过，不抛异常。</summary>
    public static LevelLibrary Load(string path)
    {
        var lib = new LevelLibrary();
        if (!File.Exists(path)) return lib;

        foreach (var raw in File.ReadLines(path))
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] == '#') continue;

            int comma = line.IndexOf(',');
            if (comma <= 0) continue;

            if (!int.TryParse(line.AsSpan(0, comma), out int index)) continue;

            string layout = line[(comma + 1)..].Trim().TrimEnd(',');
            if (layout.Length != 20) continue;
            if (layout.Any(c => c < '0' || c > '7')) continue;

            lib._levels.Add(new RaceLevel(index, layout));
        }

        lib._levels.Sort((a, b) => a.Index.CompareTo(b.Index));
        return lib;
    }

    /// <summary>把快照的占用情况压成 20 字占用串（1 有块 / 0 空 / ? 未识别）。</summary>
    public static string OccupancyOf(CellState[,] cells)
    {
        var chars = new char[20];
        for (int r = 0; r < 5; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                chars[r * 4 + c] = cells[r, c] switch
                {
                    CellState.Unknown => '?',
                    CellState.Empty => '0',
                    _ => '1',
                };
            }
        }
        return new string(chars);
    }

    /// <summary>题目要求的占用串。</summary>
    public static string OccupancyOf(RaceLevel level)
    {
        var chars = new char[20];
        for (int i = 0; i < 20; i++) chars[i] = level.Layout[i] == '0' ? '0' : '1';
        return new string(chars);
    }
}