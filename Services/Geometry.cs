namespace BusbarCursorTrackingSample.Services;

internal readonly record struct Vec2(double X, double Y)
{
    public double Length => Math.Sqrt(X * X + Y * Y);
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);
}

internal readonly record struct Vec3(double X, double Y, double Z)
{
    public double Length => Math.Sqrt(Dot(this));
    public double Dot(Vec3 other) => X * other.X + Y * other.Y + Z * other.Z;
    public Vec3 Cross(Vec3 o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);

    public Vec3 Normalized()
    {
        var length = Length;
        return length > 1e-15 ? this * (1d / length) : this;
    }

    public double[] ToArray() => [X, Y, Z];

    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
}

/// <summary>Converts the loosely typed arrays the SOLIDWORKS API returns.</summary>
internal static class ComValues
{
    public static Vec3? ToVec3(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var values = ToDoubleArray(value);
        return values.Length >= 3 ? new Vec3(values[0], values[1], values[2]) : null;
    }

    public static double[] ToDoubleArray(object value)
    {
        if (value is double[] doubles)
        {
            return doubles;
        }

        if (value is Array array)
        {
            return array.Cast<object>().Select(Convert.ToDouble).ToArray();
        }

        throw new InvalidOperationException("SOLIDWORKS returned an unexpected coordinate array.");
    }
}
