using System.Runtime.InteropServices;
using System.Text;

namespace Tapal.App.Diagnostics;

internal static partial class MacNativeAccessibilityBridge
{
    private static bool originalRulesResultEntryPointUnavailable, originalRulesUndoEntryPointUnavailable;
    private static bool FiniteOriginalRulesResult(string list, string details, string stamp) =>
        list.Length <= 1048576 && details.Length <= 4194304 && stamp.Length <= 128 &&
        !list.Contains('\0') && !details.Contains('\0') && !stamp.Contains('\0') &&
        Encoding.UTF8.GetByteCount(list) <= 4194304 && Encoding.UTF8.GetByteCount(details) <= 16777216;
    private static void TrySetOriginalRulesResultState(string list, string details, string stamp, bool canAcknowledge)
    {
        if (originalRulesResultEntryPointUnavailable || !FiniteOriginalRulesResult(list, details, stamp)) return;
        try { TapalSetAvaloniaNativeAccessibilityOriginalRulesResult(list, details, stamp, canAcknowledge ? 1 : 0); }
        catch (EntryPointNotFoundException) { originalRulesResultEntryPointUnavailable = true; }
    }
    private static void TrySetOriginalRulesUndoState(bool canUndo)
    {
        if(originalRulesUndoEntryPointUnavailable)return;
        try{TapalSetAvaloniaNativeAccessibilityOriginalRulesUndo(canUndo?1:0);}
        catch(EntryPointNotFoundException){originalRulesUndoEntryPointUnavailable=true;}
    }
    [DllImport("libAvaloniaNative", CallingConvention=CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityOriginalRulesUndo(int canUndo);
    internal static bool MatchesOriginalRulesResultReadback(string list, string details, string stamp)
    {
        if (originalRulesResultEntryPointUnavailable || !FiniteOriginalRulesResult(list, details, stamp)) return false;
        try { return TapalMatchesAvaloniaNativeAccessibilityOriginalRulesResult(list, details, stamp) == 1; }
        catch (EntryPointNotFoundException) { originalRulesResultEntryPointUnavailable = true; return false; }
    }
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityOriginalRulesResult(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string list, [MarshalAs(UnmanagedType.LPUTF8Str)] string details,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string stamp, int canAcknowledge);
    [DllImport("libAvaloniaNative", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalMatchesAvaloniaNativeAccessibilityOriginalRulesResult(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string list, [MarshalAs(UnmanagedType.LPUTF8Str)] string details,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string stamp);
}
