using System.Runtime.CompilerServices;

// Only the app assembly owns the encrypted selected-account configuration.
[assembly: InternalsVisibleTo("Tapal.App")]
[assembly: InternalsVisibleTo("Tapal.IntegrationTests")]
