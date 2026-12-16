using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MemZero.Models;

namespace MemZero.Controls
{
    public sealed class SunburstDiskControl : FrameworkElement
    {
        public static readonly DependencyProperty RootNodeProperty =
            DependencyProperty.Register(nameof(RootNode), typeof(StorageNode), typeof(SunburstDiskControl),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootChanged));

        public static readonly DependencyProperty SelectedNodeProperty =
            DependencyProperty.Register(nameof(SelectedNode), typeof(StorageNode), typeof(SunburstDiskControl),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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

        public event EventHandler<StorageNode>? NodeDoubleClicked;
        public event EventHandler? CenterHubClicked;

        private sealed record ArcSlice(
            StorageNode? Node,
            string Label,
            long SizeBytes,
            double PercentOfRoot,
            double StartAngleDeg,
            double SweepAngleDeg,
            double InnerRadius,
            double OuterRadius,
            bool IsOtherGroup,
            Color FillColor);

        private static readonly Color[] AppleFolderPalette =
        {
            Color.FromRgb(0x0A, 0x84, 0xFF), // Apple Blue
            Color.FromRgb(0x30, 0xD1, 0x58), // Apple Green
            Color.FromRgb(0xFF, 0x9F, 0x0A), // Apple Orange
            Color.FromRgb(0xBF, 0x5A, 0xF2), // Apple Purple
            Color.FromRgb(0x5A, 0xC8, 0xFA), // Apple Teal
            Color.FromRgb(0xFF, 0x45, 0x3A)  // Apple Red
        };

        private static readonly Color FileNeutralColor = Color.FromRgb(0x63, 0x63, 0x66);
        private static readonly Color OtherSliceColor = Color.FromArgb(0x88, 0x48, 0x48, 0x4A);
        private static readonly Typeface CenterTypeface = new(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        private static readonly Typeface SubTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        private readonly List<ArcSlice> _slices = new();
        private DrawingGroup? _cachedBaseDrawing;
        private Size _cachedSize;
        private ArcSlice? _hoveredSlice;
        private bool _hoverCenterHub;
        private Point _centerPt;
        private double _hubRadius;
        private readonly ToolTip _toolTip = new();

        public SunburstDiskControl()
        {
            ClipToBounds = true;
            ToolTip = _toolTip;
            _toolTip.Visibility = Visibility.Collapsed;
        }

        private static void OnRootChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SunburstDiskControl ctrl)
            {
                ctrl._hoveredSlice = null;
                ctrl.InvalidateCache();
            }
        }

        public void InvalidateCache()
        {
            _cachedBaseDrawing = null;
            InvalidateVisual();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            _cachedBaseDrawing = null;
        }

        private void EnsureBaseDrawing()
        {
            if (_cachedBaseDrawing != null && _cachedSize == RenderSize)
                return;

            _cachedSize = RenderSize;
            _slices.Clear();

            var dg = new DrawingGroup();
            using (var dc = dg.Open())
            {
                double w = ActualWidth;
                double h = ActualHeight;
                if (w < 40 || h < 40)
                {
                    _cachedBaseDrawing = dg;
                    _cachedBaseDrawing.Freeze();
                    return;
                }

                _centerPt = new Point(w / 2.0, h / 2.0);
                double maxRadius = Math.Min(w, h) * 0.46;
                _hubRadius = Math.Max(34.0, maxRadius * 0.25);

                var root = RootNode;
                if (root == null || root.SizeBytes <= 0)
                {
                    var emptyPen = new Pen(new SolidColorBrush(Color.FromArgb(0x33, 0xEB, 0xEB, 0xF5)), 1.0);
                    emptyPen.Freeze();
                    dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)), emptyPen, _centerPt, _hubRadius, _hubRadius);
                    DrawCenterText(dc, "No Scan", "Run scan to view", w);
                    _cachedBaseDrawing = dg;
                    _cachedBaseDrawing.Freeze();
                    return;
                }

                const int maxDepth = 4;
                double ringThickness = (maxRadius - _hubRadius) / maxDepth;

                BuildRingRecursive(root, root.SizeBytes, 0.0, 360.0, 0, maxDepth, _hubRadius + 4.0, ringThickness, -1);

                var sepPen = new Pen(new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), 1.2);
                sepPen.Freeze();

                foreach (var slice in _slices)
                {
                    var geom = CreateAnnularSectorGeometry(_centerPt, slice.InnerRadius, slice.OuterRadius, slice.StartAngleDeg, slice.SweepAngleDeg);
                    var brush = new SolidColorBrush(slice.FillColor);
                    brush.Freeze();
                    dc.DrawGeometry(brush, sepPen, geom);
                }

                // Center Hub
                var hubBrush = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E));
                hubBrush.Freeze();
                var hubPen = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), 1.0);
                hubPen.Freeze();
                dc.DrawEllipse(hubBrush, hubPen, _centerPt, _hubRadius, _hubRadius);

                DrawCenterText(dc, root.FormattedSize, TruncateName(root.Name, 16), w);
            }

            dg.Freeze();
            _cachedBaseDrawing = dg;
        }

        private void BuildRingRecursive(
            StorageNode parent,
            long rootTotalBytes,
            double startDeg,
            double sweepDeg,
            int depth,
            int maxDepth,
            double innerBase,
            double ringThickness,
            int parentColorIdx)
        {
            if (depth >= maxDepth || !parent.IsDirectory || parent.Children.Count == 0 || sweepDeg < 1.5)
                return;

            var ordered = parent.Children.Where(c => c.SizeBytes > 0).OrderByDescending(c => c.SizeBytes).ToList();
            if (ordered.Count == 0) return;

            long totalChildBytes = ordered.Sum(c => c.SizeBytes);
            if (totalChildBytes <= 0) return;

            double rIn = innerBase + depth * ringThickness;
            double rOut = rIn + ringThickness - 2.0;

            double curDeg = startDeg;
            long otherBytes = 0;
            int otherCount = 0;
            int colorCounter = 0;

            foreach (var child in ordered)
            {
                double childSweep = sweepDeg * ((double)child.SizeBytes / totalChildBytes);
                if (childSweep < 1.5)
                {
                    otherBytes += child.SizeBytes;
                    otherCount++;
                    continue;
                }

                int colorIdx = depth == 0 ? (colorCounter % AppleFolderPalette.Length) : parentColorIdx;
                colorCounter++;

                Color c;
                if (child.IsDirectory)
                {
                    var baseCol = AppleFolderPalette[Math.Max(0, colorIdx) % AppleFolderPalette.Length];
                    byte alpha = (byte)Math.Max(140, 240 - depth * 28);
                    c = Color.FromArgb(alpha, baseCol.R, baseCol.G, baseCol.B);
                }
                else
                {
                    byte alpha = (byte)Math.Max(110, 210 - depth * 25);
                    c = Color.FromArgb(alpha, FileNeutralColor.R, FileNeutralColor.G, FileNeutralColor.B);
                }

                double pctRoot = rootTotalBytes > 0 ? (double)child.SizeBytes * 100.0 / rootTotalBytes : 0.0;
                _slices.Add(new ArcSlice(child, child.Name, child.SizeBytes, pctRoot, curDeg, childSweep, rIn, rOut, false, c));

                if (child.IsDirectory)
                    BuildRingRecursive(child, rootTotalBytes, curDeg, childSweep, depth + 1, maxDepth, innerBase, ringThickness, colorIdx);

                curDeg += childSweep;
            }

            if (otherBytes > 0)
            {
                double otherSweep = Math.Max(0.5, (startDeg + sweepDeg) - curDeg);
                double pctRoot = rootTotalBytes > 0 ? (double)otherBytes * 100.0 / rootTotalBytes : 0.0;
                _slices.Add(new ArcSlice(null, $"Other small items ({otherCount})", otherBytes, pctRoot, curDeg, otherSweep, rIn, rOut, true, OtherSliceColor));
            }
        }

        private void DrawCenterText(DrawingContext dc, string mainText, string subText, double maxWidth)
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var mainBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
            mainBrush.Freeze();
            var subBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xEB, 0xEB, 0xF5));
            subBrush.Freeze();

            var ftMain = new FormattedText(mainText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                CenterTypeface, 14, mainBrush, dpi)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = Math.Max(40, _hubRadius * 1.75)
            };

            var ftSub = new FormattedText(subText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                SubTypeface, 10.5, subBrush, dpi)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = Math.Max(40, _hubRadius * 1.75)
            };

            dc.DrawText(ftMain, new Point(_centerPt.X - ftMain.MaxTextWidth / 2.0, _centerPt.Y - ftMain.Height + 2));
            dc.DrawText(ftSub, new Point(_centerPt.X - ftSub.MaxTextWidth / 2.0, _centerPt.Y + 3));
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            EnsureBaseDrawing();
            if (_cachedBaseDrawing != null)
                dc.DrawDrawing(_cachedBaseDrawing);

            if (_hoveredSlice != null)
            {
                var geom = CreateAnnularSectorGeometry(_centerPt, _hoveredSlice.InnerRadius, _hoveredSlice.OuterRadius,
                    _hoveredSlice.StartAngleDeg, _hoveredSlice.SweepAngleDeg);
                var hlBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
                hlBrush.Freeze();
                var hlPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)), 1.5);
                hlPen.Freeze();
                dc.DrawGeometry(hlBrush, hlPen, geom);
            }
            else if (_hoverCenterHub && RootNode?.Parent != null)
            {
                var hubPen = new Pen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), 1.8);
                hubPen.Freeze();
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x28, 0x0A, 0x84, 0xFF)), hubPen, _centerPt, _hubRadius, _hubRadius);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var pt = e.GetPosition(this);
            double dx = pt.X - _centerPt.X;
            double dy = pt.Y - _centerPt.Y;
            double r = Math.Sqrt(dx * dx + dy * dy);

            if (r <= _hubRadius)
            {
                _hoveredSlice = null;
                _hoverCenterHub = RootNode?.Parent != null;
                Cursor = _hoverCenterHub ? Cursors.Hand : Cursors.Arrow;
                _toolTip.Content = _hoverCenterHub ? $"Click to go up to {RootNode?.Parent?.Name}" : RootNode?.Name ?? "Storage Hub";
                _toolTip.IsOpen = true;
                _toolTip.Visibility = Visibility.Visible;
                InvalidateVisual();
                return;
            }

            _hoverCenterHub = false;
            double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0;
            if (angle < 0) angle += 360.0;

            ArcSlice? hit = null;
            foreach (var s in _slices)
            {
                if (r >= s.InnerRadius && r <= s.OuterRadius &&
                    angle >= s.StartAngleDeg && angle <= s.StartAngleDeg + s.SweepAngleDeg)
                {
                    hit = s;
                    break;
                }
            }

            if (!ReferenceEquals(hit, _hoveredSlice))
            {
                _hoveredSlice = hit;
                InvalidateVisual();
            }

            if (hit != null)
            {
                Cursor = hit.Node?.IsDirectory == true ? Cursors.Hand : Cursors.Arrow;
                _toolTip.Content = $"{hit.Label}\n{StorageNode.FormatBytes(hit.SizeBytes)} ({hit.PercentOfRoot:F1}%)";
                _toolTip.IsOpen = true;
                _toolTip.Visibility = Visibility.Visible;
            }
            else
            {
                Cursor = Cursors.Arrow;
                _toolTip.IsOpen = false;
                _toolTip.Visibility = Visibility.Collapsed;
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _hoveredSlice = null;
            _hoverCenterHub = false;
            _toolTip.IsOpen = false;
            _toolTip.Visibility = Visibility.Collapsed;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (_hoverCenterHub && RootNode?.Parent != null)
            {
                CenterHubClicked?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (_hoveredSlice?.Node != null)
            {
                SelectedNode = _hoveredSlice.Node;
                if (_hoveredSlice.Node.IsDirectory)
                    NodeDoubleClicked?.Invoke(this, _hoveredSlice.Node);
            }
        }

        private static Geometry CreateAnnularSectorGeometry(Point center, double rIn, double rOut, double startDeg, double sweepDeg)
        {
            if (sweepDeg >= 359.99) sweepDeg = 359.99;
            double a1 = (startDeg - 90.0) * Math.PI / 180.0;
            double a2 = (startDeg + sweepDeg - 90.0) * Math.PI / 180.0;
            bool isLarge = sweepDeg > 180.0;

            Point p1 = new(center.X + rOut * Math.Cos(a1), center.Y + rOut * Math.Sin(a1));
            Point p2 = new(center.X + rOut * Math.Cos(a2), center.Y + rOut * Math.Sin(a2));
            Point p3 = new(center.X + rIn * Math.Cos(a2), center.Y + rIn * Math.Sin(a2));
            Point p4 = new(center.X + rIn * Math.Cos(a1), center.Y + rIn * Math.Sin(a1));

            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(p1, true, true);
                ctx.ArcTo(p2, new Size(rOut, rOut), 0, isLarge, SweepDirection.Clockwise, true, true);
                ctx.LineTo(p3, true, true);
                ctx.ArcTo(p4, new Size(rIn, rIn), 0, isLarge, SweepDirection.Counterclockwise, true, true);
            }
            geom.Freeze();
            return geom;
        }

        private static string TruncateName(string text, int maxLen)
            => text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
    }
}
