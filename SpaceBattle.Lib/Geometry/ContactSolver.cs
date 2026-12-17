namespace SpaceBattle.Lib;

internal static class ContactSolver
{
    internal static Contact? Sweep(Disc[] a, Disc[] b, double x, double y, double vx, double vy)
    {
        double speed2 = vx * vx + vy * vy;
        Contact? first = null;
        foreach (var left in a)
        foreach (var right in b)
        {
            double px = x + (right.X - left.X), py = y + (right.Y - left.Y);
            double radius = left.Radius + right.Radius;
            double c = px * px + py * py - radius * radius;
            double time = 0;
            if (c > 1e-14 * radius * radius)
            {
                double approach = -(px * vx + py * vy);
                if (approach <= 0) continue;
                // Cross product avoids subtracting two large squared distances at tangency.
                double cross = px * vy - py * vx;
                double bound = radius * radius * speed2;
                double discriminant = bound - cross * cross;
                if (discriminant < -1e-14 * bound) continue;
                time = c / (approach + Math.Sqrt(Math.Max(0, discriminant)));
                if (time > 1 + 1e-14) continue;
                time = Math.Min(1, time);
            }
            if (first.HasValue && time >= first.Value.Time) continue;
            double nx = px + vx * time, ny = py + vy * time;
            double length = Math.Sqrt(nx * nx + ny * ny);
            first = new Contact(time, length == 0 ? null : (nx / length, ny / length));
            if (time == 0) return first;
        }
        return first;
    }
}
