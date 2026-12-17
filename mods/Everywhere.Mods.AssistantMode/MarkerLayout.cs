using Avalonia;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Places the whole callout inside the visible subject, including its tail. All geometry is
/// local to the overlay, so the clearance does not change between displays.
/// </summary>
public static class MarkerLayout
{
    /// <summary>
    /// Bounds of the callout and its tap target.
    /// </summary>
    public static readonly Size Size = new(44, 44);

    /// <summary>
    /// Find the closest fit to the subject center. Within each horizontal band the first
    /// free gap is bounded by a blocker edge or the target. Testing those edges also finds
    /// narrow exposed strips that a fixed grid would miss. Sort only the caller's scratch list.
    /// </summary>
    public static Rect? Find(Rect target, List<Rect> obstacles)
    {
        if (target.Width < Size.Width || target.Height < Size.Height) return null;

        var preferred = target.Center - new Vector(Size.Width / 2, Size.Height / 2);
        var center = new Rect(preferred, Size);
        if (!obstacles.Any(center.Intersects)) return center;

        obstacles.Sort(static (a, b) => a.Left.CompareTo(b.Left));
        Rect? best = null;
        var bestDistance = double.PositiveInfinity;
        SearchRow(preferred.Y);
        foreach (var obstacle in obstacles)
        {
            SearchRow(obstacle.Top - Size.Height);
            SearchRow(obstacle.Bottom);
        }

        return best;

        void SearchRow(double y)
        {
            if (y < target.Top || y + Size.Height > target.Bottom || Math.Abs(y - preferred.Y) >= bestDistance) return;

            var left = target.Left;
            foreach (var obstacle in obstacles)
            {
                if (obstacle.Bottom <= y || obstacle.Top >= y + Size.Height || obstacle.Right <= left) continue;
                if (obstacle.Left >= target.Right) break;
                TryGap(left, obstacle.Left, y);
                left = obstacle.Right;
                if (left + Size.Width > target.Right) return;
            }

            TryGap(left, target.Right, y);
        }

        void TryGap(double left, double right, double y)
        {
            if (right - left < Size.Width) return;

            var position = new Point(Math.Clamp(preferred.X, left, right - Size.Width), y);
            var distance = double.Hypot(position.X - preferred.X, y - preferred.Y);
            if (distance >= bestDistance) return;
            best = new Rect(position, Size);
            bestDistance = distance;
        }
    }
}
