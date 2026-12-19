using SIQuester.ViewModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SIQuester.Behaviors;

/// <summary>
/// Draws one rounded frame around content items that are joined to play together
/// ("join with next"), so the group is visible at a glance.
/// The frame follows the outline of the joined items only: items laid out side by side
/// that are not in the group stay outside of it.
/// </summary>
/// <remarks>
/// Lives inside the content list template, on top of its <see cref="ItemsPresenter" />:
/// <c>&lt;Grid&gt;&lt;ItemsPresenter /&gt;&lt;lb:JoinFrames /&gt;&lt;/Grid&gt;</c>.
/// It is a part of the list itself (not an adorner), so the frame always moves together with the items:
/// an adorner layer above the scrolling tree lost track of the list and drew the frame shifted
/// (e.g. a song joined with a picture got a frame lower than the items, over the answer).
/// </remarks>
public sealed class JoinFrames : FrameworkElement
{
    /// <summary>
    /// How far the frame goes around each item. Also closes the small gaps between neighbouring items,
    /// so a group becomes one shape.
    /// </summary>
    private const double Inflate = 4;

    private ItemsControl? _list;

    /// <summary>
    /// Item bounds of every group, in this element's coordinates.
    /// </summary>
    private List<List<Rect>> _groups = new();

    public JoinFrames()
    {
        IsHitTestVisible = false;
        Focusable = false;

        // Follow the layout only while the list is on screen: no handlers pile up and closed lists are freed
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        if (_list != null)
        {
            return;
        }

        _list = TemplatedParent as ItemsControl ?? ItemsControl.GetItemsOwner(this) ?? FindList();

        if (_list == null)
        {
            return;
        }

        // Joining/unjoining changes the link icon and therefore the layout: redraw after a layout pass
        _list.LayoutUpdated += OnLayoutUpdated;
        Refresh();
    }

    private ItemsControl? FindList()
    {
        DependencyObject? current = this;

        while (current != null)
        {
            current = VisualTreeHelper.GetParent(current);

            if (current is ItemsControl list)
            {
                return list;
            }
        }

        return null;
    }

    private void Detach()
    {
        if (_list == null)
        {
            return;
        }

        _list.LayoutUpdated -= OnLayoutUpdated;
        _list = null;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_list == null)
        {
            return;
        }

        // Turned off in the settings: nothing to draw, nothing to compute
        if (Visibility != Visibility.Visible)
        {
            _groups = new();
            return;
        }

        // Most lists have no joined items: skip the position math entirely (this runs after every layout pass)
        if (_groups.Count == 0 && !HasJoinedItems(_list))
        {
            return;
        }

        var groups = ComputeGroups(_list);

        if (!SameGroups(groups, _groups))
        {
            _groups = groups;
            InvalidateVisual();
        }
    }

    private static bool HasJoinedItems(ItemsControl list)
    {
        var count = list.Items.Count;

        for (var i = 0; i < count - 1; i++)
        {
            if (list.Items[i] is ContentItemViewModel item && !item.Model.WaitForFinish)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameGroups(List<List<Rect>> a, List<List<Rect>> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.SequenceEqual(pair.Second));

    private List<List<Rect>> ComputeGroups(ItemsControl list)
    {
        var result = new List<List<Rect>>();
        List<Rect>? chain = null;

        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] is not ContentItemViewModel item
                || list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container
                || !container.IsVisible)
            {
                chain = null;
                continue;
            }

            // Item bounds in this element's own coordinates: the frame is drawn exactly where the item is
            var bounds = new Rect(container.TranslatePoint(new Point(0, 0), this), container.RenderSize);

            var joinsNext = !item.Model.WaitForFinish && i < list.Items.Count - 1;

            if (chain != null)
            {
                chain.Add(bounds); // continue the current group with this item
            }
            else if (joinsNext)
            {
                chain = new List<Rect> { bounds };
            }

            if (!joinsNext && chain != null)
            {
                result.Add(chain);
                chain = null;
            }
        }

        return result;
    }

    /// <summary>
    /// Outline of a group: union of the (slightly enlarged, rounded) item rectangles.
    /// </summary>
    private static Geometry BuildOutline(List<Rect> items)
    {
        Geometry outline = Geometry.Empty;

        foreach (var rect in items)
        {
            var r = rect;
            r.Inflate(Inflate, Inflate);
            var piece = new RectangleGeometry(r, 6, 6);

            outline = outline.IsEmpty()
                ? piece
                : Geometry.Combine(outline, piece, GeometryCombineMode.Union, null);
        }

        outline.Freeze();
        return outline;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_groups.Count == 0)
        {
            return;
        }

        var accent = TryFindResource("MahApps.Brushes.Accent") as SolidColorBrush ?? Brushes.SteelBlue;

        var fill = new SolidColorBrush(Color.FromArgb(0x14, accent.Color.R, accent.Color.G, accent.Color.B));
        fill.Freeze();

        var pen = new Pen(accent, 1.5) { DashStyle = new DashStyle(new double[] { 4, 2 }, 0), LineJoin = PenLineJoin.Round };
        pen.Freeze();

        foreach (var group in _groups)
        {
            drawingContext.DrawGeometry(fill, pen, BuildOutline(group));
        }
    }
}
