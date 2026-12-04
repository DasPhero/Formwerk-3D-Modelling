using System.Numerics;
using Formwerk.Geometry;

namespace Formwerk.Features.Shapes;

/// <summary>One edge of a <see cref="ConvexSolid"/>: its two ends and the two faces that meet there (indices of the faces, outward unit normals).</summary>
internal sealed record ConvexEdge(Vector3 A, Vector3 B, int Face1, int Face2, Vector3 Normal1, Vector3 Normal2);

/// <summary>
/// A convex solid made of flat faces, for chamfer and fillet on the shapes with flat sides (F-EDG-01: prism, wedge). Every treated edge
/// becomes one or more half-spaces (a chamfer: one plane through the points at the distance <c>size</c> on both faces; a fillet: planes
/// tangent to the arc that touches both faces, around the arc), and the solid is cut by them one after the other in double precision.
/// Vertices are tracked by index and every cut edge creates one shared vertex ID, while the cap face is closed directly from the
/// unmatched boundary edges, so the topology stays watertight regardless of platform rounding.
/// </summary>
internal sealed class ConvexSolid
{
    private readonly record struct Vec3(double X, double Y, double Z)
    {
        public static Vec3 Zero => default;
        public static Vec3 UnitX => new(1, 0, 0);
        public static Vec3 UnitZ => new(0, 0, 1);

        public static Vec3 From(Vector3 v) => new(v.X, v.Y, v.Z);
        public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);

        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator *(double s, Vec3 a) => new(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator /(Vec3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

        public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vec3 Cross(Vec3 a, Vec3 b) => new(
            a.Y * b.Z - a.Z * b.Y,
            a.Z * b.X - a.X * b.Z,
            a.X * b.Y - a.Y * b.X);

        public static double DistanceSquared(Vec3 a, Vec3 b)
        {
            var d = a - b;
            return Dot(d, d);
        }

        public static Vec3 Normalize(Vec3 v)
        {
            var length = Math.Sqrt(Dot(v, v));
            return length > 0 ? v / length : Zero;
        }
    }

    private sealed record EdgeInfo(ConvexEdge Edge, int VertexA, int VertexB, int Face1, int Face2, Vec3 Normal1, Vec3 Normal2);

    /// <summary>A cut may use at most this much of the width of each face next to the edge.</summary>
    private const double Margin = 0.45;

    private const double MinInnerAngle = 15; // degrees: an edge sharper than this, or flatter than the other limit, is left as it is
    private const double MaxInnerAngle = 172;
    private const double MinCornerAngle = 20; // an edge that ends at a corner of a face sharper than this (a needle) is left as it is
    private const int QuarterSteps = 8;
    private const double OnPlane = 1e-9;

    private readonly List<Vec3> _vertices = [];
    private List<List<int>> _faces;
    private readonly List<EdgeInfo> _edgeInfos;
    private readonly List<ConvexEdge> _edges;

    /// <param name="faces">The faces as polygons that are counter-clockwise seen from outside.</param>
    public ConvexSolid(IEnumerable<IReadOnlyList<Vector3>> faces)
    {
        var vertexIds = new Dictionary<(int, int, int), int>();
        int GetVertexId(Vector3 v)
        {
            var key = ((int)MathF.Round(v.X * 1e4f), (int)MathF.Round(v.Y * 1e4f), (int)MathF.Round(v.Z * 1e4f));
            if (vertexIds.TryGetValue(key, out var id)) return id;
            id = _vertices.Count;
            _vertices.Add(Vec3.From(v));
            vertexIds[key] = id;
            return id;
        }

        _faces = [];
        foreach (var face in faces)
        {
            var ids = new List<int>(face.Count);
            foreach (var v in face)
            {
                var id = GetVertexId(v);
                if (ids.Count == 0 || ids[^1] != id) ids.Add(id);
            }

            while (ids.Count > 1 && ids[0] == ids[^1]) ids.RemoveAt(ids.Count - 1);
            if (ids.Count >= 3) _faces.Add(ids);
        }

        _edgeInfos = FindEdges(_faces, _vertices);
        _edges = [.. _edgeInfos.Select(e => e.Edge)];
    }

    public IReadOnlyList<ConvexEdge> Edges => _edges;

    /// <summary>
    /// Cuts every edge that <paramref name="select"/> picks, with a chamfer or a fillet of <paramref name="size"/> (too big a size is cut
    /// down to what the faces next to the edge allow). Edges that are almost flat or very sharp are left alone.
    /// </summary>
    public void Treat(Func<ConvexEdge, bool> select, float size, EdgeKind kind)
    {
        // all cuts are worked out on the original solid, then applied
        var planes = new List<(Vec3 Normal, double Offset)>();
        foreach (var info in _edgeInfos)
        {
            if (select(info.Edge)) planes.AddRange(PlanesOf(info, size, kind));
        }

        foreach (var (normal, offset) in planes) Clip(normal, offset);
    }

    private List<(Vec3 Normal, double Offset)> PlanesOf(EdgeInfo info, double size, EdgeKind kind)
    {
        var a = _vertices[info.VertexA];
        var b = _vertices[info.VertexB];
        var e = Vec3.Normalize(b - a);
        var f1 = _faces[info.Face1];
        var f2 = _faces[info.Face2];
        Vec3 d1 = Inward(f1, a, e), d2 = Inward(f2, a, e);
        var alpha = Math.Acos(Math.Clamp(Vec3.Dot(d1, d2), -1.0, 1.0)) * 180 / Math.PI; // the angle between the faces inside the material
        if (alpha < MinInnerAngle || alpha > MaxInnerAngle) return [];

        // at the end of a needle (a corner of a face of only a few degrees) the cuts of neighbouring edges would meet in nothing
        foreach (var face in new[] { f1, f2 })
        {
            if (CornerAngle(face, info.VertexA) < MinCornerAngle || CornerAngle(face, info.VertexB) < MinCornerAngle) return [];
        }

        var width = Math.Min(Width(f1, a, d1), Width(f2, a, d2));
        var halfAngle = alpha * Math.PI / 360;

        if (kind == EdgeKind.Chamfer)
        {
            var s = Math.Min(size, Margin * width);
            var normal = Vec3.Normalize(info.Normal1 + info.Normal2);
            return [(normal, Vec3.Dot(normal, a + s * d1))];
        }

        // a circle of the radius r that touches both faces: its tangent points are r / tan(angle / 2) from the edge
        var radius = Math.Min(size, Margin * width * Math.Tan(halfAngle));
        var tangent = radius / Math.Tan(halfAngle);
        var center = a + tangent * d1 - radius * info.Normal1;
        var turn = Math.Acos(Math.Clamp(Vec3.Dot(info.Normal1, info.Normal2), -1.0, 1.0));
        var steps = Math.Max(2, (int)Math.Ceiling(QuarterSteps * turn / (Math.PI / 2)));
        var result = new List<(Vec3, double)>(steps);
        for (var k = 0; k < steps; k++)
        {
            // planes touching the arc in the middle of each of its pieces: together they lie around the arc
            var f = (k + 0.5) / steps;
            var normal = Vec3.Normalize((Math.Sin((1 - f) * turn) * info.Normal1 + Math.Sin(f * turn) * info.Normal2) / Math.Sin(turn));
            result.Add((normal, Vec3.Dot(normal, center) + radius));
        }

        return result;
    }

    /// <summary>The angle in degrees that the face has at its corner at <paramref name="cornerId"/>.</summary>
    private double CornerAngle(List<int> face, int cornerId)
    {
        var index = face.IndexOf(cornerId);
        if (index < 0) return 180;
        var corner = _vertices[face[index]];
        var a = _vertices[face[(index + face.Count - 1) % face.Count]] - corner;
        var b = _vertices[face[(index + 1) % face.Count]] - corner;
        return Math.Acos(Math.Clamp(Vec3.Dot(Vec3.Normalize(a), Vec3.Normalize(b)), -1.0, 1.0)) * 180 / Math.PI;
    }

    /// <summary>The direction in the face that leads from the edge (through <paramref name="onEdge"/>, along <paramref name="edgeDirection"/>) into the face.</summary>
    private Vec3 Inward(List<int> face, Vec3 onEdge, Vec3 edgeDirection)
    {
        var center = Vec3.Zero;
        foreach (var id in face) center += _vertices[id];
        center /= face.Count;
        var toCenter = center - onEdge;
        return Vec3.Normalize(toCenter - edgeDirection * Vec3.Dot(toCenter, edgeDirection));
    }

    /// <summary>How far the face reaches away from the edge, in the direction <paramref name="inward"/>.</summary>
    private double Width(List<int> face, Vec3 onEdge, Vec3 inward)
    {
        var max = double.NegativeInfinity;
        foreach (var id in face)
        {
            var d = Vec3.Dot(_vertices[id] - onEdge, inward);
            if (d > max) max = d;
        }

        return max;
    }

    // ---- cutting --------------------------------------------------------------------------------------

    /// <summary>Keeps what is on the side of the plane where <c>dot(normal, p) &lt;= offset</c>.</summary>
    private void Clip(Vec3 normal, double offset)
    {
        var dist = new double[_vertices.Count];
        var side = new int[_vertices.Count];
        var visited = new bool[_vertices.Count];
        var anyOutside = false;
        var anyInside = false;

        foreach (var face in _faces)
        {
            foreach (var id in face)
            {
                if (visited[id]) continue;
                visited[id] = true;
                var d = Vec3.Dot(normal, _vertices[id]) - offset;
                dist[id] = d;
                if (d > OnPlane) { side[id] = 1; anyOutside = true; }
                else if (d < -OnPlane) { side[id] = -1; anyInside = true; }
                else side[id] = 0;
            }
        }

        if (!anyOutside || !anyInside) return; // plane does not cut through the solid

        var cuts = new Dictionary<(int, int), int>();
        int CutVertex(int a, int b)
        {
            var key = a < b ? (a, b) : (b, a);
            if (cuts.TryGetValue(key, out var id)) return id;
            var (u, v) = key;
            var du = dist[u];
            var dv = dist[v];
            var t = Math.Clamp(du / (du - dv), 0.0, 1.0);
            var p = _vertices[u] + (_vertices[v] - _vertices[u]) * t;
            id = _vertices.Count;
            _vertices.Add(p);
            cuts[key] = id;
            return id;
        }

        var result = new List<List<int>>(_faces.Count + 1);
        foreach (var face in _faces)
        {
            var hasInside = false;
            foreach (var id in face)
            {
                if (side[id] < 0) { hasInside = true; break; }
            }

            if (!hasInside) continue;

            var kept = new List<int>(face.Count + 1);
            for (var i = 0; i < face.Count; i++)
            {
                var a = face[i];
                var b = face[(i + 1) % face.Count];
                var sa = side[a];
                var sb = side[b];
                if (sa <= 0) kept.Add(a);
                if ((sa < 0 && sb > 0) || (sa > 0 && sb < 0)) kept.Add(CutVertex(a, b));
            }

            if (kept.Count >= 3) result.Add(kept);
        }

        // Every directed edge of the kept faces whose reverse is missing lies on the cut opening;
        // reversing those boundary edges traces the exact counter-clockwise cap face(s).
        var directed = new HashSet<(int, int)>();
        foreach (var face in result)
        {
            for (var i = 0; i < face.Count; i++) directed.Add((face[i], face[(i + 1) % face.Count]));
        }

        var capEdges = new Dictionary<int, List<int>>();
        foreach (var (u, v) in directed)
        {
            if (directed.Contains((v, u))) continue;
            if (!capEdges.TryGetValue(v, out var list)) capEdges[v] = list = [];
            list.Add(u);
        }

        while (capEdges.Count > 0)
        {
            var start = capEdges.Keys.First();
            var path = new List<int> { start };
            var current = start;
            while (capEdges.TryGetValue(current, out var targets) && targets.Count > 0)
            {
                var next = targets[^1];
                targets.RemoveAt(targets.Count - 1);
                if (targets.Count == 0) capEdges.Remove(current);

                var loopAt = path.IndexOf(next);
                if (loopAt >= 0)
                {
                    var cycle = path.GetRange(loopAt, path.Count - loopAt);
                    if (cycle.Count >= 3) result.Add(cycle);
                    path.RemoveRange(loopAt, path.Count - loopAt);
                    if (path.Count == 0) break;
                    path.Add(next);
                    current = next;
                }
                else
                {
                    path.Add(next);
                    current = next;
                }
            }
        }

        _faces = result;
    }

    // ---- edges and mesh -------------------------------------------------------------------------------

    private static Vec3 NormalOf(List<int> face, List<Vec3> vertices)
    {
        var sum = Vec3.Zero; // Newell: robust for any convex polygon
        for (var i = 0; i < face.Count; i++)
        {
            Vec3 a = vertices[face[i]], b = vertices[face[(i + 1) % face.Count]];
            sum += new Vec3((a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y));
        }

        return Vec3.Normalize(sum);
    }

    private static List<EdgeInfo> FindEdges(List<List<int>> faces, List<Vec3> vertices)
    {
        var normals = faces.Select(f => NormalOf(f, vertices)).ToArray();
        var seen = new Dictionary<(int, int), int>();
        var edges = new List<EdgeInfo>();
        for (var f = 0; f < faces.Count; f++)
        {
            var face = faces[f];
            for (var i = 0; i < face.Count; i++)
            {
                int a = face[i], b = face[(i + 1) % face.Count];
                if (seen.Remove((b, a), out var otherFace))
                {
                    var n1 = normals[otherFace];
                    var n2 = normals[f];
                    var pub = new ConvexEdge(
                        vertices[a].ToVector3(), vertices[b].ToVector3(),
                        otherFace, f, n1.ToVector3(), n2.ToVector3());
                    edges.Add(new EdgeInfo(pub, a, b, otherFace, f, n1, n2));
                }
                else
                {
                    seen[(a, b)] = f;
                }
            }
        }

        return edges;
    }

    /// <summary>The solid as one mesh: every face is split into triangles around its middle.</summary>
    public MeshData ToMesh()
    {
        var remap = new Dictionary<int, int>();
        var vertices = new List<Vector3>();
        int Map(int id)
        {
            if (remap.TryGetValue(id, out var mapped)) return mapped;
            mapped = vertices.Count;
            vertices.Add(_vertices[id].ToVector3());
            remap[id] = mapped;
            return mapped;
        }

        var indices = new List<int>();
        foreach (var face in _faces)
        {
            if (face.Count < 3) continue;
            var corners = new int[face.Count];
            for (var i = 0; i < face.Count; i++) corners[i] = Map(face[i]);

            if (corners.Length == 3)
            {
                indices.AddRange(corners);
                continue;
            }

            var center = Vec3.Zero;
            foreach (var id in face) center += _vertices[id];
            var middle = vertices.Count;
            vertices.Add((center / face.Count).ToVector3());
            for (var i = 0; i < corners.Length; i++) indices.AddRange([middle, corners[i], corners[(i + 1) % corners.Length]]);
        }

        return new MeshData([.. vertices], [.. indices]);
    }
}
