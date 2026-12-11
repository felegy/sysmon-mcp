namespace SysMon.Metrics;

/// <param name="Id">The container ID shortened to 12 chars.</param>
/// <param name="Runtime">docker, containerd, podman, crio or kubernetes (unprefixed ID under kubepods).</param>
public sealed record ContainerRef(string Id, string Runtime);
