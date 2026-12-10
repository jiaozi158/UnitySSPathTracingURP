using System;
using System.Collections.Generic;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// Deferred disposal for recreated GPU resources (avoids freeing buffers while GPU frames are rendering).
// Tick() is driven once per rendered frame from ScreenSpacePathTracingAccumulation.TickBvhOnce().
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
public static class PathTracingDeferredRelease
{
    // Sized for multi-camera queuing (Game + Scene + Reflection Probe faces) before native resources are disposed.
    const int k_FramesToKeep = 6;

    static readonly List<(IDisposable item, int releaseAt)> s_Pending =
        new List<(IDisposable, int)>();

    static int s_Frame;

    public static int PendingCount => s_Pending.Count;

    public static void Add(IDisposable item)
    {
        if (item == null) return;
        s_Pending.Add((item, s_Frame + k_FramesToKeep));
    }

    /// <summary>Advance a frame and dispose whatever has aged out.</summary>
    public static void Tick()
    {
        s_Frame++;
        if (s_Pending.Count == 0) return;

        // Dispose in insertion order so acceleration structures are freed before their owning RayTracingContext.
        int due = 0;
        while (due < s_Pending.Count && s_Frame >= s_Pending[due].releaseAt)
            due++;

        for (int i = 0; i < due; i++)
        {
            try { s_Pending[i].item?.Dispose(); }
            catch (Exception) { /* already disposed */ }
        }
        if (due > 0)
            s_Pending.RemoveRange(0, due);
    }

    /// <summary>Disposes all pending resources immediately in insertion order.</summary>
    public static void Flush()
    {
        for (int i = 0; i < s_Pending.Count; i++)
        {
            try { s_Pending[i].item?.Dispose(); }
            catch (Exception) { }
        }
        s_Pending.Clear();
    }
}
