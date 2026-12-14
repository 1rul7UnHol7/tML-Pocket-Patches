using System;
using System.Diagnostics;
using System.Threading;

namespace MobileLauncher.Patches.FrameRate;

internal sealed class FramePacer
{
    private readonly long interval;
    private long deadline;

    internal FramePacer(int framesPerSecond) => interval = (long)Math.Ceiling((double)Stopwatch.Frequency / framesPerSecond);

    internal void Reset() => deadline = 0;

    internal bool WaitForNextFrame(bool nativeFramePacingActive)
    {
        if (nativeFramePacingActive)
        {
            deadline = 0;
            return false;
        }
        WaitForNextFrame();
        return true;
    }

    internal void WaitForNextFrame()
    {
        long now = Stopwatch.GetTimestamp();
        if (deadline == 0 || now - deadline >= interval) deadline = now;
        while (now < deadline)
        {
            double remainingMs = (deadline - now) * 1000.0 / Stopwatch.Frequency;
            if (remainingMs >= 2.0) Thread.Sleep(Math.Max(1, (int)remainingMs - 1));
            else if (remainingMs >= 0.4) Thread.Yield();
            else Thread.SpinWait(16);
            now = Stopwatch.GetTimestamp();
        }
        deadline += interval;
    }
}
