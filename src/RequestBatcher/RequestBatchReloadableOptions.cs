namespace RequestBatcher;

internal sealed class RequestBatchReloadableOptions
{
    public int MaxConcurrency { get; set; }

    // Fields are not bound by the configuration binder.
    internal string? Error;
}
