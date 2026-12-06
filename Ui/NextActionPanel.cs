namespace SharpAgent.Ui;

public sealed class NextActionPanel : Panel
{
    readonly List<Size> _sizes = [];
    int _firstRow;

    protected override Size MeasureOverride(Size availableSize)
    {
        _sizes.Clear();
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            _sizes.Add(child.DesiredSize);
        }
        double width = _sizes.Sum(size => size.Width);
        if (_sizes.Count == 0) return new();
        double available = Math.Min(width, availableSize.Width);
        _firstRow = _sizes.Count;
        if (_sizes.Count > 1 && width > available)
        {
            double readable = _sizes.Sum(size => Math.Min(size.Width, 150));
            if (readable > available)
                _firstRow = Enumerable.Range(1, _sizes.Count - 1).MinBy(split =>
                    Math.Max(_sizes.Take(split).Sum(size => size.Width), _sizes.Skip(split).Sum(size => size.Width)));
        }
        MeasureRow(0, _firstRow);
        MeasureRow(_firstRow, _sizes.Count);
        return new Size(available, RowHeight(0, _firstRow) + RowHeight(_firstRow, _sizes.Count));

        void MeasureRow(int start, int end)
        {
            double scale = RowScale(start, end, available);
            for (int i = start; i < end; i++)
                InternalChildren[i].Measure(new Size(_sizes[i].Width * scale, availableSize.Height));
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        ArrangeRow(0, _firstRow, 0);
        ArrangeRow(_firstRow, _sizes.Count, RowHeight(0, _firstRow));
        return finalSize;

        void ArrangeRow(int start, int end, double y)
        {
            double scale = RowScale(start, end, finalSize.Width);
            double x = 0;
            for (int i = start; i < end; i++)
            {
                double width = _sizes[i].Width * scale;
                InternalChildren[i].Arrange(new Rect(x, y, width, _sizes[i].Height));
                x += width;
            }
        }
    }

    double RowScale(int start, int end, double width)
    {
        double desired = 0;
        for (int i = start; i < end; i++) desired += _sizes[i].Width;
        return desired > width ? width / desired : 1;
    }

    double RowHeight(int start, int end)
    {
        double height = 0;
        for (int i = start; i < end; i++) height = Math.Max(height, _sizes[i].Height);
        return height;
    }
}
