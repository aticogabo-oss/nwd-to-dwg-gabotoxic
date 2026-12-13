using System;
using System.Collections.Generic;

namespace NwdToDwg.Core.Geometry
{
    public readonly struct Vec3 : IEquatable<Vec3>
    {
        public readonly double X;
        public readonly double Y;
        public readonly double Z;

        public Vec3(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Vec3 Zero => new Vec3(0, 0, 0);
        public static Vec3 UnitX => new Vec3(1, 0, 0);
        public static Vec3 UnitY => new Vec3(0, 1, 0);
        public static Vec3 UnitZ => new Vec3(0, 0, 1);

        public double LengthSquared => X * X + Y * Y + Z * Z;
        public double Length => Math.Sqrt(LengthSquared);

        public Vec3 Normalized()
        {
            double len = Length;
            if (len < 1e-15) return Zero;
            return new Vec3(X / len, Y / len, Z / len);
        }

        public static Vec3 operator +(Vec3 a, Vec3 b) => new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator -(Vec3 a) => new Vec3(-a.X, -a.Y, -a.Z);
        public static Vec3 operator *(Vec3 a, double s) => new Vec3(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator *(double s, Vec3 a) => new Vec3(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator /(Vec3 a, double s) => new Vec3(a.X / s, a.Y / s, a.Z / s);

        public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vec3 Cross(Vec3 a, Vec3 b) => new Vec3(
            a.Y * b.Z - a.Z * b.Y,
            a.Z * b.X - a.X * b.Z,
            a.X * b.Y - a.Y * b.X);

        public static double DistanceSquared(Vec3 a, Vec3 b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            double dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        public static double Distance(Vec3 a, Vec3 b) => Math.Sqrt(DistanceSquared(a, b));

        public bool IsFinite =>
            !double.IsNaN(X) && !double.IsInfinity(X) &&
            !double.IsNaN(Y) && !double.IsInfinity(Y) &&
            !double.IsNaN(Z) && !double.IsInfinity(Z);

        public bool Equals(Vec3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
        public override bool Equals(object? obj) => obj is Vec3 other && Equals(other);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + X.GetHashCode();
                hash = hash * 31 + Y.GetHashCode();
                hash = hash * 31 + Z.GetHashCode();
                return hash;
            }
        }

        public override string ToString() => $"({X:F4}, {Y:F4}, {Z:F4})";
    }

    public readonly struct Triangle
    {
        public readonly int A;
        public readonly int B;
        public readonly int C;

        public Triangle(int a, int b, int c)
        {
            A = a;
            B = b;
            C = c;
        }

        public Triangle Flipped() => new Triangle(A, C, B);
    }

    public readonly struct ColorRgba
    {
        public readonly byte R;
        public readonly byte G;
        public readonly byte B;
        public readonly byte A;

        public ColorRgba(byte r, byte g, byte b, byte a = 255)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        public static ColorRgba DefaultGray => new ColorRgba(180, 180, 180, 255);
    }

    public enum UnitSystem
    {
        Millimeters = 0,
        Centimeters = 1,
        Meters = 2,
        Inches = 3,
        Feet = 4
    }

    public enum LayerMode
    {
        NavisworksLayer = 0,
        SourceFile = 1,
        SingleLayerZero = 2
    }

    public enum FallbackMode
    {
        ThickenThenMesh = 0,
        StrictSolidOnly = 1,
        BoundingBoxSolid = 2
    }

    public enum ExtractionScope
    {
        Visible = 0,
        All = 1,
        Selection = 2,
        SectionBox = 3
    }

    public sealed class ExportOptions
    {
        public UnitSystem TargetUnits { get; set; } = UnitSystem.Meters;
        public LayerMode LayerMode { get; set; } = LayerMode.NavisworksLayer;
        public FallbackMode FallbackMode { get; set; } = FallbackMode.ThickenThenMesh;
        public ExtractionScope Scope { get; set; } = ExtractionScope.Visible;
        public bool DetectAnalyticPrimitives { get; set; } = true;
        public bool OptimizeCoplanarFaces { get; set; } = true;
        public double WeldToleranceMeters { get; set; } = 1e-4; // 0.1 mm
        public double ThickenThicknessMeters { get; set; } = 0.002; // 2 mm
        public int MaxHoleFillEdges { get; set; } = 64;
        public string FallbackLayerName { get; set; } = "NWD_FALLBACK_MESH";
        public bool WriteXData { get; set; } = true;
        public int DwgVersionYear { get; set; } = 2018;
        public int MaxSolidMeshTriangles { get; set; } = 400;
        public int MaxOptimizeTriangles { get; set; } = 80;
        public bool SplitBySourceFile { get; set; } = false;

        public double MetersToTargetUnits(double meters)
        {
            return TargetUnits switch
            {
                UnitSystem.Millimeters => meters * 1000.0,
                UnitSystem.Centimeters => meters * 100.0,
                UnitSystem.Meters => meters,
                UnitSystem.Inches => meters / 0.0254,
                UnitSystem.Feet => meters / 0.3048,
                _ => meters
            };
        }

        public double GetWeldToleranceInTargetUnits() => MetersToTargetUnits(WeldToleranceMeters);
        public double GetThickenThicknessInTargetUnits() => MetersToTargetUnits(ThickenThicknessMeters);
    }

    public sealed class ExtractedItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string HierarchyPath { get; set; } = string.Empty;
        public string LayerName { get; set; } = "0";
        public string SourceFileName { get; set; } = string.Empty;
        public ColorRgba Color { get; set; } = ColorRgba.DefaultGray;
        public List<Vec3> Vertices { get; set; } = new List<Vec3>();
        public List<Triangle> Triangles { get; set; } = new List<Triangle>();
    }

    public sealed class RepairedShell
    {
        public List<Vec3> Vertices { get; set; } = new List<Vec3>();
        public List<Triangle> Triangles { get; set; } = new List<Triangle>();
        public bool IsClosedWatertight { get; set; }
        public bool IsManifold { get; set; }
        public double SignedVolume { get; set; }
        public int HolesFilled { get; set; }
        public int BoundaryEdgeCount { get; set; }
        public int NonManifoldEdgeCount { get; set; }
        public Vec3 MinBounds { get; set; }
        public Vec3 MaxBounds { get; set; }
    }
}
