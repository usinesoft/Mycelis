namespace Mycelis.Mesh;

/// <summary>Metadata shared by all nodes of the mesh. For now it only carries a version.</summary>
public sealed record MeshMetadata(long Version)
{
    public static MeshMetadata Initial { get; } = new(0);
}
