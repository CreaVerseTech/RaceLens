using System;
using System.Collections.Generic;
using RaceLens.Core;

namespace RaceLens.App;

/// <summary>
/// 开局盘面合规性判定。华容道标准开局只有两种配比：
///   两个空格 + 1 个 2×2 + 4 个长条(各 2 格) + 6 个 1×1  = 2+4+8+6 = 20
///   两个空格 + 1 个 2×2 + 5 个长条(各 2 格) + 4 个 1×1  = 2+4+10+4 = 20
/// 这里用回溯穷举判断占用图能否被上述任一配比合法铺满。
/// </summary>
public static class BoardValidity
{
    public sealed record Result(bool Ok, string Reason);

    public static Result Check(CellState[,] cells)
    {
        int rows = cells.GetLength(0);
        int cols = cells.GetLength(1);
        if (rows != 5 || cols != 4) return new Result(false, $"棋盘应为 4 列 5 行，当前 {cols}×{rows}");

        var occupied = new bool[rows, cols];
        int empty = 0, unknown = 0;
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            var s = cells[r, c];
            if (s == CellState.Empty) { empty++; continue; }
            if (s == CellState.Unknown) { unknown++; continue; }
            occupied[r, c] = true;
        }

        if (unknown > 0) return new Result(false, $"{unknown} 个格子没识别出来，把镜头调稳或重新标定空盘");
        if (empty != 2) return new Result(false, $"空格有 {empty} 个，标准开局是 2 个");

        // 两种合法配比
        foreach (var (bars, soldiers) in new[] { (4, 6), (5, 4) })
        {
            var grid = (bool[,])occupied.Clone();
            if (TryFill(grid, rows, cols, 1, bars, soldiers))
                return new Result(true, $"合规：2 空 + 1 个 2×2 + {bars} 个长条 + {soldiers} 个底块");
        }

        return new Result(false, Describe(occupied, rows, cols));
    }

    private static bool TryFill(bool[,] occ, int rows, int cols, int caocao, int bars, int soldiers)
    {
        int pos = -1;
        for (int i = 0; i < rows * cols && pos < 0; i++)
            if (!occ[i / cols, i % cols]) pos = i;

        if (pos < 0) return caocao == 0 && bars == 0 && soldiers == 0;

        int r = pos / cols, c = pos % cols;

        if (caocao > 0 && r + 1 < rows && c + 1 < cols
            && !occ[r, c + 1] && !occ[r + 1, c] && !occ[r + 1, c + 1])
        {
            occ[r, c] = occ[r, c + 1] = occ[r + 1, c] = occ[r + 1, c + 1] = true;
            if (TryFill(occ, rows, cols, caocao - 1, bars, soldiers)) return true;
            occ[r, c] = occ[r, c + 1] = occ[r + 1, c] = occ[r + 1, c + 1] = false;
        }

        if (bars > 0)
        {
            if (c + 1 < cols && !occ[r, c + 1])
            {
                occ[r, c] = occ[r, c + 1] = true;
                if (TryFill(occ, rows, cols, caocao, bars - 1, soldiers)) return true;
                occ[r, c] = occ[r, c + 1] = false;
            }
            if (r + 1 < rows && !occ[r + 1, c])
            {
                occ[r, c] = occ[r + 1, c] = true;
                if (TryFill(occ, rows, cols, caocao, bars - 1, soldiers)) return true;
                occ[r, c] = occ[r + 1, c] = false;
            }
        }

        if (soldiers > 0)
        {
            occ[r, c] = true;
            if (TryFill(occ, rows, cols, caocao, bars, soldiers - 1)) return true;
            occ[r, c] = false;
        }

        return false;
    }

    private static string Describe(bool[,] occ, int rows, int cols)
    {
        // 找出最大的连续同形区域，给一句人话
        int singles = 0;
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            if (!occ[r, c]) continue;
            bool rightFree = c + 1 < cols && !occ[r, c + 1];
            bool downFree = r + 1 < rows && !occ[r + 1, c];
            if (rightFree && downFree) singles++;
        }
        return "摆法和标准开局不符：应为 2 个空格、1 个 2×2、3~5 个长条、2~6 个底块，且不能有错位或斜放";
    }
}