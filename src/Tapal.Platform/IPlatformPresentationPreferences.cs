// SPDX-License-Identifier: Apache-2.0
using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.Platform;

/// <summary>Optional borrowed native preference cache owned by the actual platform services.</summary>
/// <remarks>Consumers do not dispose the source. Refresh requests carry no native or action authority.</remarks>
public interface IPlatformPresentationPreferences
{
    ISystemPresentationPreferencesSource? PresentationPreferencesSource { get; }
    event EventHandler? PresentationPreferencesRefreshRequested;
}
