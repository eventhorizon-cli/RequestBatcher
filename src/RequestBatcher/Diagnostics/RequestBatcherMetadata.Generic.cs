namespace RequestBatcher.Diagnostics;

internal sealed class RequestBatcherMetadata<TRequest>(string? batcherName = null)
    : RequestBatcherMetadata(RequestBatcherRequestType.GetName(typeof(TRequest)), batcherName)
{
    /// <summary>
    /// Identifies this registration's BufferQueue topic and named reloadable options independently of the public name.
    /// </summary>
    public string BatcherId { get; } = $"request-batcher-{Guid.NewGuid():N}";
}
