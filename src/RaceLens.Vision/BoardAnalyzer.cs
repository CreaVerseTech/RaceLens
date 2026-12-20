using System;
using System.Collections.Generic;
using OpenCvSharp;
using OpenCvSharp.Aruco;
using RaceLens.Core;

namespace RaceLens.Vision;

/// <summary>
/// 华容道标准盘面：横向 4 格、纵向 5 格（宽 400 / 高 500）。
/// 管线：BGRA -> (可选 ArUco 标定) 透视校正 -> 逐格 ROI 判态 -> 投票去抖 -> 终局判定。
/// </summary>
public sealed class BoardAnalyzer : IBoardAnalyzer, IDisposable
{
    // 华容道是竖着的：4 列宽、5 行高，别写成 5 列 4 行，那样整盘坐标全反。
    public const int Rows = 5;
    public const int Cols = 4;
    public const int CellPx = 100;
    public const int CanonicalWidth = Cols * CellPx;   // 400（横向 4 格）
    public const int CanonicalHeight = Rows * CellPx;  // 500（纵向 5 格）

    // 出口：底部正中两列、最下两行，曹操 2×2 从这里滑出
    private const int ExitRow = 3;
    private const int ExitCol = 1;

    private static readonly int InsetPx = (int)(CellPx * 0.12);   // 12
    private static readonly int RoiSize = CellPx - InsetPx * 2;   // 76

    private const int StableFrames = 3;
    private const int SolvedFrames = 5;
    private const double BlackLuma = 74.0;

    private readonly CellState[,] _stable = new CellState[Rows, Cols];
    private readonly CellState[,] _candidate = new CellState[Rows, Cols];
    private readonly int[,] _votes = new int[Rows, Cols];
    private readonly double[,] _baseLuma = new double[Rows, Cols];
    private bool[] _baseSet = new bool[Rows * Cols];

    private Mat? _homography;
    private Point2f[]? _quadCache;
    private bool _markerLock;
    private int _quadRejectStreak;
    private long _lastSequence = -1;
    private long _solvedStreak;
    private bool _solved;

    private ArucoDetector? _detector;

    public bool IsCalibrated { get; private set; }

    /// <summary>
    /// 只有用户明确贴了四角 ArUco 标记才打开。默认整帧对齐：
    /// 华容道盘面是灰/木色，4x4 字典容易把格线误检成标记，误锁会整盘错位。
    /// </summary>
    public bool UseMarkerCalibration { get; set; }

    public bool HasArUcoLock => _markerLock;
    public bool HasBoardLock => _quadCache is not null;
    public int SolvedStreak => (int)_solvedStreak;
    public string LastExitCells { get; private set; } = "";
    public string LastExitLuma { get; private set; } = "";

    /// <summary>出口 4 个格子各自的亮度，用于排查为什么判不进终局。</summary>
    /// <summary>
    /// 出口是不是一整块：看 2×2 内部两条交界带与两侧格内亮度的落差。
    /// 落差大说明那是两个方块的接缝，曹操还没占满出口。
    /// </summary>
    private static bool ExitIsOneTile(Mat canonical)
    {
        int seamX = (ExitCol + 1) * CellPx;
        int seamY = (ExitRow + 1) * CellPx;
        int top = ExitRow * CellPx;
        int left = ExitCol * CellPx;
        int span = 2 * CellPx;

        double vSeam = LumaRect(canonical, seamX - 2, top + 8, 4, span - 16);
        double vInner = (LumaRect(canonical, seamX - 18, top + 8, 12, span - 16)
                       + LumaRect(canonical, seamX + 6, top + 8, 12, span - 16)) / 2;

        double hSeam = LumaRect(canonical, left + 8, seamY - 2, span - 16, 4);
        double hInner = (LumaRect(canonical, left + 8, seamY - 18, span - 16, 12)
                       + LumaRect(canonical, left + 8, seamY + 6, span - 16, 12)) / 2;

        const double SeamTolerance = 15;
        return Math.Abs(vSeam - vInner) < SeamTolerance
            && Math.Abs(hSeam - hInner) < SeamTolerance;
    }

    private static double LumaRect(Mat img, int x, int y, int w, int h)
    {
        x = Math.Clamp(x, 0, img.Width - 1);
        y = Math.Clamp(y, 0, img.Height - 1);
        w = Math.Clamp(w, 1, img.Width - x);
        h = Math.Clamp(h, 1, img.Height - y);

        var roi = new Mat(img, new Rect(x, y, w, h));
        using var gray = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
        return Cv2.Mean(gray).Val0;
    }

    private string CaptureExitLuma(Mat canonical)
    {
        var parts = new List<string>();
        for (int r = ExitRow; r < ExitRow + 2; r++)
            for (int c = ExitCol; c < ExitCol + 2; c++)
            {
                var roi = new Rect(c * CellPx + InsetPx, r * CellPx + InsetPx, RoiSize, RoiSize);
                using var cell = new Mat(canonical, roi);
                var mean = Cv2.Mean(cell);
                parts.Add((mean.Val0 * 0.114 + mean.Val1 * 0.587 + mean.Val2 * 0.299).ToString("0"));
            }
        return string.Join(",", parts);
    }
    public int FramesSinceCalibration { get; private set; }
    public bool Solved => _solved;
    public double LastDurationMs { get; private set; }

    public BoardSnapshot? Analyze(ReadOnlySpan<byte> bgra, in FrameMeta meta)
    {
        if (meta.Sequence == _lastSequence) return null;
        _lastSequence = meta.Sequence;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        unsafe
        {
            fixed (byte* ptr = bgra)
            {
                using var src = Mat.FromPixelData(meta.Height, meta.Width, MatType.CV_8UC4, (IntPtr)ptr, meta.Stride);
                return AnalyzeCore(src, meta, started);
            }
        }
    }

    private BoardSnapshot? AnalyzeCore(Mat bgra, in FrameMeta meta, long started)
    {
        using var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);

        using var canonical = new Mat();
        if (!TryWarpToCanonical(bgr, canonical))
            Cv2.Resize(bgr, canonical, new Size(CanonicalWidth, CanonicalHeight), 0, 0, InterpolationFlags.Area);

        int valid = 0;
        var cells = new CellState[Rows, Cols];

        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                var roi = new Rect(c * CellPx + InsetPx, r * CellPx + InsetPx, RoiSize, RoiSize);
                var (state, _) = ClassifyCell(canonical, roi, r, c);

                if (state != CellState.Unknown) valid++;

                if (state == _candidate[r, c] && state != CellState.Unknown)
                {
                    if (_votes[r, c] < StableFrames) _votes[r, c]++;
                }
                else
                {
                    _candidate[r, c] = state;
                    _votes[r, c] = 1;
                }

                if (_votes[r, c] >= StableFrames && state != CellState.Unknown)
                {
                    _stable[r, c] = state;
                }

                cells[r, c] = _stable[r, c];
            }
        }

        LastExitLuma = CaptureExitLuma(canonical);

        bool exitOccupied = true;
        for (int r = ExitRow; r < ExitRow + 2; r++)
            for (int c = ExitCol; c < ExitCol + 2; c++)
                if (cells[r, c] is CellState.Empty or CellState.Unknown)
                    exitOccupied = false;

        LastExitCells = $"{cells[ExitRow, ExitCol]}/{cells[ExitRow, ExitCol + 1]}/{cells[ExitRow + 1, ExitCol]}/{cells[ExitRow + 1, ExitCol + 1]} luma={LastExitLuma}";

        // 出口被占还不够：四格可能来自不同方块。要求出口内部没有白缝，才是曹操整块压上去。
        if (exitOccupied && valid >= 18 && IsCalibrated && ExitIsOneTile(canonical))
        {
            _solvedStreak++;
        }
        else
        {
            _solvedStreak = 0;
            _solved = false;
        }

        if (_solvedStreak >= SolvedFrames) _solved = true;

        LastDurationMs = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        return new BoardSnapshot(
            meta.Sequence,
            meta.TimestampTicks,
            (CellState[,])cells.Clone(),
            IsCalibrated,
            valid,
            exitOccupied,
            _solved);
    }

    /// <summary>
    /// 对齐到 400×500 标准图。
    /// 优先用贴了 ArUco 的单应矩阵；否则自动找棋盘外框（最大四边形）做透视校正；
    /// 都失败才退回整帧缩放——那种情况下棋盘必须正好占满画面，否则格子会整体错位。
    /// </summary>
    private bool TryWarpToCanonical(Mat bgr, Mat dst)
    {
        if (UseMarkerCalibration && _homography is null && FramesSinceCalibration < 45)
        {
            FramesSinceCalibration++;
            TryDetectCorners(bgr);
        }

        if (_homography is null)
            TryTrackBoardQuad(bgr);

        if (_homography is null) return false;

        Cv2.WarpPerspective(bgr, dst, _homography, new Size(CanonicalWidth, CanonicalHeight), InterpolationFlags.Linear);
        return true;
    }

    /// <summary>
    /// 找最大四边形轮廓当棋盘外框。相机固定，所以结果做平滑而不是每帧硬切，
    /// 避免一次误检就把整盘打歪。
    /// </summary>
    private void TryTrackBoardQuad(Mat bgr)
    {
        Point2f[]? quad = DetectBoardQuad(bgr);

        if (quad is null)
        {
            // 偶尔丢一两帧不算数，别把已经锁定的框扔掉
            if (_quadCache is not null && ++_quadRejectStreak < 15) return;
            _quadCache = null;
            _quadRejectStreak = 0;
            _homography?.Dispose();
            _homography = null;
            return;
        }

        if (_quadCache is null)
        {
            _quadCache = quad;
            RebuildHomography(quad);
            return;
        }

        double drift = 0;
        for (int i = 0; i < 4; i++)
        {
            float dx = quad[i].X - _quadCache[i].X;
            float dy = quad[i].Y - _quadCache[i].Y;
            drift += Math.Sqrt(dx * dx + dy * dy);
        }
        drift /= 4;

        if (drift < 6)
        {
            _quadRejectStreak = 0;
            for (int i = 0; i < 4; i++)
            {
                _quadCache[i] = new Point2f(
                    _quadCache[i].X + (quad[i].X - _quadCache[i].X) * 0.15f,
                    _quadCache[i].Y + (quad[i].Y - _quadCache[i].Y) * 0.15f);
            }
            RebuildHomography(_quadCache);
        }
        else if (++_quadRejectStreak > 30)
        {
            // 相机确实被挪动了，接受新位置
            _quadCache = quad;
            _quadRejectStreak = 0;
            RebuildHomography(quad);
        }
    }

    private void RebuildHomography(Point2f[] quad)
    {
        var dstPts = new[]
        {
            new Point2f(0, 0),
            new Point2f(CanonicalWidth, 0),
            new Point2f(CanonicalWidth, CanonicalHeight),
            new Point2f(0, CanonicalHeight),
        };

        using var srcArr = InputArray.Create(quad);
        using var dstArr = InputArray.Create(dstPts);
        _homography?.Dispose();
        _homography = Cv2.GetPerspectiveTransform(srcArr, dstArr);
    }

    private static Point2f[]? DetectBoardQuad(Mat bgr)
    {
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);

            using var blur = new Mat();
            Cv2.GaussianBlur(gray, blur, new Size(5, 5), 0);

            using var edges = new Mat();
            Cv2.Canny(blur, edges, 40, 120);

            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(edges, edges, MorphTypes.Close, kernel, iterations: 2);

            Cv2.FindContours(edges, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours.Length == 0) return null;

            double frameArea = bgr.Rows * (double)bgr.Cols;
            double bestArea = 0;
            Point[]? best = null;

            foreach (var contour in contours)
            {
                double area = Cv2.ContourArea(contour);
                if (area < frameArea * 0.12 || area > frameArea * 0.985) continue;

                double perimeter = Cv2.ArcLength(contour, true);
                if (perimeter <= 0) continue;

                var approx = Cv2.ApproxPolyDP(contour, 0.02 * perimeter, true);
                if (approx.Length != 4) continue;
                if (!Cv2.IsContourConvex(approx)) continue;

                // 盘面是 4:5（竖着），手机横竖拿都可能，所以长宽比放宽到 0.55~2.2，
                // 只用来排除明显不是矩形的杂物
                var (w, h) = QuadSize(approx);
                double ratio = Math.Max(w, h) / Math.Max(1.0, Math.Min(w, h));
                if (ratio < 0.55 || ratio > 2.2) continue;

                if (area > bestArea)
                {
                    bestArea = area;
                    best = approx;
                }
            }

            return best is null ? null : OrderCorners(best);
        }
        catch
        {
            return null;
        }
    }

    private static (double Width, double Height) QuadSize(Point[] quad)
    {
        double top = Dist(quad[0], quad[1]);
        double bottom = Dist(quad[2], quad[3]);
        double left = Dist(quad[0], quad[3]);
        double right = Dist(quad[1], quad[2]);
        return ((top + bottom) / 2, (left + right) / 2);
    }

    private static double Dist(Point a, Point b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>按 左上 / 右上 / 右下 / 左下 排序。顺序搞错会得到镜像或转 90° 的盘面。</summary>
    private static Point2f[] OrderCorners(Point[] quad)
    {
        var pts = quad.Select(p => new Point2f(p.X, p.Y)).ToArray();

        Point2f tl = pts[0], br = pts[0], tr = pts[0], bl = pts[0];
        float minSum = float.MaxValue, maxSum = float.MinValue, minDiff = float.MaxValue, maxDiff = float.MinValue;

        foreach (var p in pts)
        {
            float sum = p.X + p.Y;
            float diff = p.X - p.Y;

            if (sum < minSum) { minSum = sum; tl = p; }
            if (sum > maxSum) { maxSum = sum; br = p; }
            if (diff > maxDiff) { maxDiff = diff; tr = p; }
            if (diff < minDiff) { minDiff = diff; bl = p; }
        }

        return new[] { tl, tr, br, bl };
    }

    private void TryDetectCorners(Mat bgr)
    {
        try
        {
            _detector ??= CreateDetector();
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);

            _detector.DetectMarkers(gray, out Point2f[][] corners, out int[] ids, out Point2f[][] _);
            if (ids.Length < 4) return;

            var lookup = new Dictionary<int, Point2f>();
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] is < 0 or > 3) continue;
                var pts = corners[i];
                if (pts.Length < 4) continue;

                float cx = 0, cy = 0;
                foreach (var p in pts) { cx += p.X; cy += p.Y; }
                lookup[ids[i]] = new Point2f(cx / pts.Length, cy / pts.Length);
            }

            if (lookup.Count < 4) return;

            float[] xs = { lookup[0].X, lookup[1].X, lookup[2].X, lookup[3].X };
            float[] ys = { lookup[0].Y, lookup[1].Y, lookup[2].Y, lookup[3].Y };
            float minX = MathF.Min(MathF.Min(xs[0], xs[1]), MathF.Min(xs[2], xs[3]));
            float maxX = MathF.Max(MathF.Max(xs[0], xs[1]), MathF.Max(xs[2], xs[3]));
            float minY = MathF.Min(MathF.Min(ys[0], ys[1]), MathF.Min(ys[2], ys[3]));
            float maxY = MathF.Max(MathF.Max(ys[0], ys[1]), MathF.Max(ys[2], ys[3]));
            if (maxX - minX < 80 || maxY - minY < 80) return;

            Point2f tl, tr, br, bl;
            if (MathF.Abs(lookup[0].X - minX) < 1e-3f && MathF.Abs(lookup[0].Y - minY) < 1e-3f)
            {
                tl = lookup[0]; tr = lookup[1]; br = lookup[2]; bl = lookup[3];
            }
            else
            {
                tl = lookup[0]; tr = lookup[1]; br = lookup[2]; bl = lookup[3];
            }

            var srcPts = new[] { tl, tr, br, bl };
            var dstPts = new[]
            {
                new Point2f(0, 0),
                new Point2f(CanonicalWidth, 0),
                new Point2f(CanonicalWidth, CanonicalHeight),
                new Point2f(0, CanonicalHeight),
            };

            using var srcArr = InputArray.Create(srcPts);
            using var dstArr = InputArray.Create(dstPts);
            _homography?.Dispose();
            _homography = Cv2.GetPerspectiveTransform(srcArr, dstArr);
            _markerLock = true;
        }
        catch
        {
            // 标定失败不影响主流程：退回整帧缩放
        }
    }

    private static ArucoDetector CreateDetector()
    {
        var dict = CvAruco.GetPredefinedDictionary(PredefinedDictionaryType.Dict4X4_50);
        var parameters = new DetectorParameters
        {
            CornerRefinementMethod = CornerRefineMethod.Subpix,
            MinMarkerPerimeterRate = 0.02f,
            DetectInvertedMarker = true,
        };
        return new ArucoDetector(dict, parameters, new RefineParameters());
    }

    private (CellState state, double confidence) ClassifyCell(Mat canonical, Rect roi, int row, int col)
    {
        using var cell = new Mat(canonical, roi);

        var mean = Cv2.Mean(cell);
        double luma = (mean.Val0 * 0.114 + mean.Val1 * 0.587 + mean.Val2 * 0.299);

        using var gray = new Mat();
        Cv2.CvtColor(cell, gray, ColorConversionCodes.BGR2GRAY);

        double whiteDotScore = DetectWhiteDot(gray);

        int baseIndex = row * Cols + col;
        bool hasBase = _baseSet[baseIndex];
        double baseLuma = hasBase ? _baseLuma[row, col] : 128.0;

        // 1) 黑面：整体很暗，或者有清晰白点（磁吸黑面）。
        if (whiteDotScore > 0.55 && luma < 130)
            return (CellState.FaceDownBlack, whiteDotScore);

        if (luma < (hasBase ? Math.Min(BlackLuma, baseLuma - 45) : BlackLuma))
            return (CellState.FaceDownBlack, 0.8);

        // 2) 与空盘基准比较，差异足够大才算有块。
        if (hasBase)
        {
            if (Math.Abs(luma - baseLuma) > 26)
                return (CellState.FaceUp, Math.Min(1.0, Math.Abs(luma - baseLuma) / 60.0));
            return (CellState.Empty, 1.0 - Math.Abs(luma - baseLuma) / 26.0);
        }

        // 3) 无标定时用亮度 + 饱和度启发式。
        double sat = Cv2.Mean(cell).Val1 - Cv2.Mean(cell).Val0;
        if (luma > 150 && sat > 40)
            return (CellState.Empty, 0.4);

        return (CellState.FaceUp, 0.5);
    }

    /// <summary>检测黑面上的白色实心点：亮斑 + 圆度 + 填充率。</summary>
    private static double DetectWhiteDot(Mat gray)
    {
        try
        {
            using var bright = new Mat();
            Cv2.Threshold(gray, bright, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
            Cv2.MorphologyEx(bright, bright, MorphTypes.Open, kernel);

            Cv2.FindContours(bright, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

            double cellArea = gray.Rows * gray.Cols;
            double best = 0;

            foreach (var contour in contours)
            {
                double area = Cv2.ContourArea(contour);
                if (area < cellArea * 0.02 || area > cellArea * 0.6) continue;

                double perimeter = Cv2.ArcLength(contour, true);
                if (perimeter <= 0) continue;

                double circularity = 4 * Math.PI * area / (perimeter * perimeter);
                if (circularity < 0.72 || circularity > 1.25) continue;

                double radius = Math.Sqrt(area / Math.PI);
                double fill = area / (Math.PI * radius * radius);
                if (fill < 0.65) continue;

                best = Math.Max(best, Math.Min(1.0, circularity * 0.6 + fill * 0.4));
            }

            return best;
        }
        catch
        {
            return 0;
        }
    }

    public bool CalibrateEmptyBoard(ReadOnlySpan<byte> bgra, in FrameMeta meta)
    {
        unsafe
        {
            fixed (byte* ptr = bgra)
            {
                using var src = Mat.FromPixelData(meta.Height, meta.Width, MatType.CV_8UC4, (IntPtr)ptr, meta.Stride);
                using var bgr = new Mat();
                Cv2.CvtColor(src, bgr, ColorConversionCodes.BGRA2BGR);

                using var canonical = new Mat();
                if (!TryWarpToCanonical(bgr, canonical))
                    Cv2.Resize(bgr, canonical, new Size(CanonicalWidth, CanonicalHeight), 0, 0, InterpolationFlags.Area);

                for (int r = 0; r < Rows; r++)
                {
                    for (int c = 0; c < Cols; c++)
                    {
                        var roi = new Rect(c * CellPx + InsetPx, r * CellPx + InsetPx, RoiSize, RoiSize);
                        using var cell = new Mat(canonical, roi);
                        var mean = Cv2.Mean(cell);
                        _baseLuma[r, c] = mean.Val0 * 0.114 + mean.Val1 * 0.587 + mean.Val2 * 0.299;
                        _baseSet[r * Cols + c] = true;
                    }
                }

                IsCalibrated = true;
                return true;
            }
        }
    }

    public void Reset()
    {
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                _stable[r, c] = CellState.Unknown;
                _candidate[r, c] = CellState.Unknown;
                _votes[r, c] = 0;
            }
        }

        _solvedStreak = 0;
        _solved = false;
        _lastSequence = -1;
    }

    public void Dispose()
    {
        _homography?.Dispose();
        _homography = null;
        _detector?.Dispose();
        _detector = null;
    }
}
