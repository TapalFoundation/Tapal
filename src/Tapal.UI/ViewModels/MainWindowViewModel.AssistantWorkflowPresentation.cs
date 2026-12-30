// SPDX-License-Identifier: Apache-2.0
namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The presentation consumes the same privacy generation as the real workflow.
    // Neither getter creates an operation, changes consent, or admits a new provider.
    internal long AssistantWorkflowPrivacyGeneration => Interlocked.Read(ref aiPrivacyGeneration);
    internal bool MayPresentAssistantWorkflow => !Volatile.Read(ref disposed) &&
        !Volatile.Read(ref startupShutdownRequested) && initialized && IsAiEnabled &&
        IsAiInspector && IsAiActionWorkspaceVisible;
}
