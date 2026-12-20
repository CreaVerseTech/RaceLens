using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace RaceLens.App;

/// <summary>把 20 位摆法画成 4 列 × 5 行的小棋盘，用于出题预览。</summary>
internal static class BoardPreview
{
    private static readonly Color EmptyColor = Color.FromArgb(255, 22, 22, 24);
    private static readonly Color CaoColor = Color.FromArgb(255, 176, 68, 60);
    private static readonly Color SoldierColor = Color.FromArgb(255, 74, 78, 85);

    // 2..6 号长条，五种低饱和色，互相能分开又不晃眼
    private static readonly Color[] BarColors =
    {
        Color.FromArgb(255, 62, 107, 140),
        Color.FromArgb(255, 138, 90, 68),
        Color.FromArgb(255, 91, 122, 91),
        Color.FromArgb(255, 122, 90, 126),
        Color.FromArgb(255, 140, 122, 62),
    };

    public static void Render(Grid host, string? layout)
    {
        host.Children.Clear();
        host.RowDefinitions.Clear();
        host.ColumnDefinitions.Clear();

        for (int c = 0; c < 4; c++) host.ColumnDefinitions.Add(new ColumnDefinition());
        for (int r = 0; r < 5; r++) host.RowDefinitions.Add(new RowDefinition());

        if (layout is null || layout.Length != 20) return;

        for (int i = 0; i < 20; i++)
        {
            int r = i / 4, c = i % 4;
            int code = layout[i] - '0';

            var cell = new Border
            {
                Background = new SolidColorBrush(ColorOf(code)),
                Margin = new Thickness(1),
                CornerRadius = new CornerRadius(1),
            };

            // 曹操和空格不做标记，长条/兵描个浅边，直播里也能看清分界
            if (code >= 2)
            {
                cell.BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
                cell.BorderThickness = new Thickness(1);
            }

            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, c);
            host.Children.Add(cell);
        }
    }

    private static Color ColorOf(int code) => code switch
    {
        0 => EmptyColor,
        1 => CaoColor,
        7 => SoldierColor,
        _ => BarColors[(code - 2) % BarColors.Length],
    };
}