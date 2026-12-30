namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderAccountWriterStore
{
    private readonly object accountWriterGate = new();
    private ProviderAccountWriter? accountWriter;

    public ProviderAccountWriter AccountWriter
    {
        get
        {
            lock (accountWriterGate)
                return accountWriter ??= new ProviderAccountWriter(this, () =>
                {
                    var admitted = layout.Inspect();
                    layout.Admit(admitted);
                    return admitted.DatabasePath;
                });
        }
    }
}
