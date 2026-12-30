using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

// Internal comparison only. The real UI service privately issues its view from
// its configured root/read. This neither opens a path nor authorizes a SQL read;
// Data separately proves its genuine retained source/row/registered ingress.
internal interface IProfilePhotoSourcePathMapping : IAsyncDisposable
{
    void RequireRetainedSource();
    int MeasureNativeComponents(ReadOnlySpan<byte> actualRawScalar, ProfileLogicalSqlTextEncoding actualEncoding);
    void WriteNativeComponents(ReadOnlySpan<byte> actualRawScalar, ProfileLogicalSqlTextEncoding actualEncoding,
        Span<byte> admittedDestination);
}
