using System.Diagnostics;
using RDPDeck.Core.History;

namespace RDPDeck.Windows.Integration;

/// <summary>
/// Read-only detector checking whether Microsoft Remote Desktop Connection (mstsc.exe)
/// is currently open so RDPDeck can warn the user before editing MRU history.
/// Never terminates or interacts with existing mstsc.exe processes.
/// </summary>
public sealed class WindowsRdcProcessInspector : IRdcProcessInspector
{
    public bool IsMstscRunning()
    {
        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName("mstsc");
            return processes.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (processes is not null)
            {
                foreach (var proc in processes)
                {
                    try { proc.Dispose(); } catch { /* ignore */ }
                }
            }
        }
    }
}
