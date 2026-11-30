using CSMath;
using NetTopologySuite.Geometries;

namespace Cad2Nc.Core;

internal readonly record struct CadVector(double X, double Y, double Z)
{
    public static CadVector From(XYZ p) => new(p.X, p.Y, p.Z);
    public static CadVector operator +(CadVector a, CadVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static CadVector operator -(CadVector a, CadVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static CadVector operator *(CadVector a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public CadVector Normalized() => Length > 1e-15 && double.IsFinite(Length)
        ? this * (1 / Length) : throw new CadImportException("CAD normal is zero or invalid.");
    public static CadVector Cross(CadVector a, CadVector b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}

/// <summary>Double precision affine transform: columns are transformed basis vectors.</summary>
internal readonly record struct CadTransform(CadVector X, CadVector Y, CadVector Z, CadVector Origin)
{
    public static CadTransform Identity => new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), default);
    public CadVector Vector(CadVector p) => X * p.X + Y * p.Y + Z * p.Z;
    public CadVector Point(CadVector p) => Vector(p) + Origin;
    public CadTransform Then(CadTransform child) => new(Vector(child.X), Vector(child.Y), Vector(child.Z), Point(child.Origin));
    public static CadTransform Scale(double x, double y, double z) => new(new(x, 0, 0), new(0, y, 0), new(0, 0, z), default);
    public static CadTransform Translation(CadVector p) => Identity with { Origin = p };
    public static CadTransform Rotation(double angle) =>
        new(new(Math.Cos(angle), Math.Sin(angle), 0), new(-Math.Sin(angle), Math.Cos(angle), 0), new(0, 0, 1), default);

    public static CadTransform Ocs(XYZ normal)
    {
        var z = CadVector.From(normal).Normalized();
        // AutoCAD arbitrary-axis algorithm (the 1/64 threshold is part of the format).
        var x = CadVector.Cross(Math.Abs(z.X) < 1.0 / 64 && Math.Abs(z.Y) < 1.0 / 64
            ? new(0, 1, 0) : new(0, 0, 1), z).Normalized();
        return new(x, CadVector.Cross(z, x), z, default);
    }
}

internal sealed record CadLineRecord(string Layer, string EntityType, string Handle, LineString Line);
