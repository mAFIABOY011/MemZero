using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MemZero.Models;
using MemZero.Services;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using ToolTip = System.Windows.Controls.ToolTip;

namespace MemZero.Controls;

public class CushionTreemapControl : FrameworkElement
{
    private sealed record TreemapCell(Rect Bounds, StorageNode Node, FileCategory Category);

    private static readonly SolidColorBrush BgBrush;
    private static readonly Pen DefaultBorderPen;
    private static readonly Pen SelectedBorderPen;
    private static readonly Dictionary<FileCategory, LinearGradientBrush> CategoryBrushes = new();

    static CushionTreemapControl()
    {
        BgBrush = new SolidColorBrush(Color.FromArgb(204, 12, 18, 30));
        BgBrush.Freeze();

        DefaultBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(80, 56, 189, 248)), 0.75);
        DefaultBorderPen.Freeze();

        SelectedBorderPen = new Pen(Brushes.White, 1.8);
        SelectedBorderPen.Freeze();

        foreach (FileCategory cat in Enum.GetValues<FileCategory>())
        {
            var baseColor = (Color)ColorConverter.ConvertFromString(StorageAnalyzerService.GetCategoryColorHex(cat));
            const double highlightDot = 0.75;
            Color light = ScaleColor(baseColor, 1.15 * highlightDot + 0.25);
            Color dark = ScaleColor(baseColor, 0.52);

            var brush = new LinearGradientBrush(light, dark, new Point(0, 0), new Point(1, 1));
            brush.Freeze();
            CategoryBrushes[cat] = brush;
        }
    }

    private readonly List<TreemapCell> _cells = new();
    private TreemapCell? _hoveredCell;
    private readonly ToolTip _toolTip = new();

    public static readonly DependencyProperty RootNodeProperty =
        DependencyProperty.Register(nameof(RootNode), typeof(StorageNode), typeof(CushionTreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootNodeChanged));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(nameof(SelectedNode), typeof(StorageNode), typeof(CushionTreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public StorageNode? RootNode
    {
        get => (StorageNode?)GetValue(RootNodeProperty);
        set => SetValue(RootNodeProperty, value);
    }

    public StorageNode? SelectedNode
    {
        get => (StorageNode?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public event Action<StorageNode>? NodeDoubleClicked;

    public CushionTreemapControl()
    {
        ToolTip = _toolTip;
        _toolTip.Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse;
        _toolTip.Background = new SolidColorBrush(Color.FromRgb(28, 32, 43));
        _toolTip.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
        _toolTip.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        _toolTip.BorderThickness = new Thickness(1);
    }

    private static void OnRootNodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CushionTreemapControl ctrl)
        {
            ctrl._hoveredCell = null;
        ctrl._cachedBaseDrawing = null;
            ctrl.InvalidateVisual();
        }
    }

    private DrawingGroup? _cachedBaseDrawing;
    private StorageNode? _cachedRoot;
    private System.Windows.Size _cachedSize;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        if (!(ActualWidth >= 10 && ActualHeight >= 10))
            return;

        var fullRect = new Rect(0, 0, ActualWidth, ActualHeight);

        if (_cachedBaseDrawing == null || !ReferenceEquals(_cachedRoot, RootNode) ||
            Math.Abs(_cachedSize.Width - ActualWidth) > 0.5 || Math.Abs(_cachedSize.Height - ActualHeight) > 0.5)
        {
            _cells.Clear();
            _cachedRoot = RootNode;
            _cachedSize = new System.Windows.Size(ActualWidth, ActualHeight);

            var group = new DrawingGroup();
            using (var gdc = group.Open())
            {
                gdc.DrawRectangle(BgBrush, null, fullRect);
                if (RootNode != null && RootNode.SizeBytes > 0)
                {
                    var items = CollectRenderNodes(RootNode, maxItems: 350);
                    if (items.Count > 0)
                    {
                        Squarify(items, fullRect);
                        foreach (var cell in _cells)
                        {
                            var brush = CategoryBrushes.TryGetValue(cell.Category, out var b) ? b : CategoryBrushes[FileCategory.Other];
                            var pen = cell.Bounds.Width >= 2 && cell.Bounds.Height >= 2 ? DefaultBorderPen : null;
                            gdc.DrawRectangle(brush, pen, cell.Bounds);
                        }
                    }
                }
            }
            group.Freeze();
            _cachedBaseDrawing = group;
        }

        dc.DrawDrawing(_cachedBaseDrawing);

        if (_hoveredCell != null && _hoveredCell.Node != SelectedNode && _hoveredCell.Bounds.Width >= 2 && _hoveredCell.Bounds.Height >= 2)
            dc.DrawRectangle(null, SelectedBorderPen, _hoveredCell.Bounds);

        if (SelectedNode != null)
        {
            var sel = _cells.FirstOrDefault(c => ReferenceEquals(c.Node, SelectedNode));
            if (sel != null && sel.Bounds.Width >= 2 && sel.Bounds.Height >= 2)
                dc.DrawRectangle(null, SelectedBorderPen, sel.Bounds);
        }
    }

    private static List<(StorageNode Node, long Size)> CollectRenderNodes(StorageNode root, int maxItems)
    {
        var list = new List<(StorageNode, long)>();
        foreach (var child in root.Children)
        {
            if (child.SizeBytes <= 0) continue;
            if (child.IsDirectory && child.Children.Count > 0 && list.Count < maxItems / 2)
            {
                foreach (var grandChild in child.Children.Take(24))
                {
                    if (grandChild.SizeBytes > 0)
                        list.Add((grandChild, grandChild.SizeBytes));
                }
            }
            else
            {
                list.Add((child, child.SizeBytes));
            }
            if (list.Count >= maxItems) break;
        }

        return list.OrderByDescending(x => x.Item2).ToList();
    }

    private void Squarify(List<(StorageNode Node, long Size)> items, Rect bounds)
    {
        double totalSize = items.Sum(x => (double)x.Size);
        if (totalSize <= 0 || bounds.Width < 2 || bounds.Height < 2) return;

        double totalArea = bounds.Width * bounds.Height;
        var scaled = items.Select(x => (x.Node, Area: (x.Size / totalSize) * totalArea)).ToList();

        var row = new List<(StorageNode Node, double Area)>();
        Rect remaining = bounds;
        int idx = 0;

        while (idx < scaled.Count && remaining.Width >= 1 && remaining.Height >= 1)
        {
            double shortSide = Math.Min(remaining.Width, remaining.Height);
            var candidate = scaled[idx];

            if (row.Count == 0 || WorstAspect(row, shortSide) >= WorstAspect(row.Append(candidate), shortSide))
            {
                row.Add(candidate);
                idx++;
            }
            else
            {
                remaining = LayoutRow(row, remaining);
                row.Clear();
            }
        }

        if (row.Count > 0 && remaining.Width >= 1 && remaining.Height >= 1)
            LayoutRow(row, remaining);
    }

    private static double WorstAspect(IEnumerable<(StorageNode Node, double Area)> row, double width)
    {
        double sum = 0, max = 0, min = double.MaxValue;
        foreach (var item in row)
        {
            sum += item.Area;
            if (item.Area > max) max = item.Area;
            if (item.Area < min) min = item.Area;
        }
        if (sum <= 0 || min <= 0) return double.MaxValue;
        double w2 = width * width;
        double s2 = sum * sum;
        return Math.Max((w2 * max) / s2, s2 / (w2 * min));
    }

    private Rect LayoutRow(List<(StorageNode Node, double Area)> row, Rect bounds)
    {
        double rowArea = row.Sum(x => x.Area);
        bool horizontal = bounds.Width < bounds.Height;

        if (horizontal)
        {
            double rowHeight = Math.Min(bounds.Height, rowArea / Math.Max(1, bounds.Width));
            double x = bounds.X;
            foreach (var item in row)
            {
                double w = Math.Max(1, item.Area / Math.Max(1, rowHeight));
                if (x + w > bounds.Right) w = bounds.Right - x;
                if (w >= 1 && rowHeight >= 1)
                {
                    var rect = new Rect(x, bounds.Y, w, rowHeight);
                    _cells.Add(new TreemapCell(rect, item.Node, ResolveCategory(item.Node)));
                }
                x += w;
            }
            return new Rect(bounds.X, bounds.Y + rowHeight, bounds.Width, Math.Max(0, bounds.Height - rowHeight));
        }
        else
        {
            double rowWidth = Math.Min(bounds.Width, rowArea / Math.Max(1, bounds.Height));
            double y = bounds.Y;
            foreach (var item in row)
            {
                double h = Math.Max(1, item.Area / Math.Max(1, rowWidth));
                if (y + h > bounds.Bottom) h = bounds.Bottom - y;
                if (rowWidth >= 1 && h >= 1)
                {
                    var rect = new Rect(bounds.X, y, rowWidth, h);
                    _cells.Add(new TreemapCell(rect, item.Node, ResolveCategory(item.Node)));
                }
                y += h;
            }
            return new Rect(bounds.X + rowWidth, bounds.Y, Math.Max(0, bounds.Width - rowWidth), bounds.Height);
        }
    }

    private static FileCategory ResolveCategory(StorageNode node)
    {
        if (!node.IsDirectory) return node.Category;
        return node.Children.Count > 0 ? node.Children[0].Category : FileCategory.Other;
    }

    private static Color ScaleColor(Color c, double factor)
    {
        byte r = (byte)Math.Clamp(c.R * factor, 0, 255);
        byte g = (byte)Math.Clamp(c.G * factor, 0, 255);
        byte b = (byte)Math.Clamp(c.B * factor, 0, 255);
        return Color.FromRgb(r, g, b);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pos = e.GetPosition(this);
        var hit = _cells.FirstOrDefault(c => c.Bounds.Contains(pos));
        if (hit != _hoveredCell)
        {
            _hoveredCell = hit;
            _toolTip.IsOpen = false;
            if (hit != null && RootNode != null && RootNode.SizeBytes > 0)
            {
                double pct = (hit.Node.SizeBytes * 100.0) / RootNode.SizeBytes;
                _toolTip.Content = $"{hit.Node.FullPath}\n{hit.Node.FormattedSize} ({pct:F1}% of current view)";
                _toolTip.IsOpen = true;
            }
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredCell = null;
        _toolTip.IsOpen = false;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Point pos = e.GetPosition(this);
        var hit = _cells.FirstOrDefault(c => c.Bounds.Contains(pos));
        if (hit == null) return;

        SelectedNode = hit.Node;
        if (e.ClickCount == 2 && hit.Node.IsDirectory)
        {
            NodeDoubleClicked?.Invoke(hit.Node);
        }
    }
}
