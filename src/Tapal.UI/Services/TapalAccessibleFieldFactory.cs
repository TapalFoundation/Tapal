// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Design;

namespace Tapal.App.Services;

/// <summary>
/// Tapal adoption adapter for Framework's <see cref="LabeledTextField"/> (<c>R1204 / C1006</c>
/// and <c>INNVT-FRAMEWORK-ACCESSIBILITY-1</c>). Enforces explicit accessible naming without falling
/// back to placeholders, verbatim raw text preservation, persistent hint/error help semantics,
/// minimum touch sizing (&gt;= 44px), and no-side-effect binding discipline.
/// </summary>
public static class TapalAccessibleFieldFactory
{
    public const double MinimumTouchTargetHeight = 44d;

    public static LabeledTextField CreateField(
        string label,
        string? text = null,
        string? placeholderText = null,
        string? hintText = null,
        string? errorText = null,
        string? accessibleLabel = null,
        bool isReadOnly = false,
        bool showLabel = true,
        bool showHint = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var field = new LabeledTextField
        {
            Label = label,
            Text = text,
            PlaceholderText = placeholderText,
            HintText = hintText,
            ErrorText = errorText,
            AccessibleLabel = string.IsNullOrWhiteSpace(accessibleLabel) ? label : accessibleLabel,
            IsReadOnly = isReadOnly,
            ShowLabel = showLabel,
            ShowHint = showHint,
            MinHeight = Math.Max(MinimumTouchTargetHeight, DesignMetrics.MinTouchSize),
        };

        return field;
    }

    public static bool TryReadAccessibilityState(
        LabeledTextField field,
        out string? resolvedInputName,
        out string? resolvedHelpText,
        out bool isInvalidVisual,
        out double inputMinHeight)
    {
        ArgumentNullException.ThrowIfNull(field);
        var inputBox = field.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault()
            ?? field.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (inputBox is null)
        {
            resolvedInputName = null;
            resolvedHelpText = null;
            isInvalidVisual = false;
            inputMinHeight = 0d;
            return false;
        }

        resolvedInputName = AutomationProperties.GetName(inputBox);
        resolvedHelpText = AutomationProperties.GetHelpText(inputBox);
        isInvalidVisual = inputBox.Classes.Contains("invalid");
        inputMinHeight = inputBox.MinHeight;
        return true;
    }
}
