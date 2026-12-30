using System.Runtime.CompilerServices;

// Only test assemblies inspect internal IMAP protocol types for integration fixtures.
[assembly: InternalsVisibleTo("Tapal.IntegrationTests")]
