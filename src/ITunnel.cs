using System;

namespace FFXIVTv;

public interface ITunnel : IDisposable
{
    string  Name { get; }
    string  Status { get; }
    string? TunnelUrl { get; }
}
