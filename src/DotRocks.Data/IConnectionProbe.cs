namespace DotRocks.Data;

/// <summary>Verifies connectivity for transports whose logical Open performs no I/O.</summary>
internal interface IConnectionProbe
{
    Task<bool> CanConnectAsync(CancellationToken cancellationToken);
}
