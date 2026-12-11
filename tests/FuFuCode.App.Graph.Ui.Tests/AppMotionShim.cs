using System;
using Avalonia.Controls;

// The graph sources are compiled here without FuFuCode.App. These stand in for the two app
// services GraphCanvas reads, with the values the app itself uses in self-test mode:
// motion reduced, so every animation lands on its end state at once.
namespace FuFuCode.App.Views
{
    internal static class Motion
    {
        public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(250);
        public static bool Reduced => true;

        public static IDisposable AnimateValue(double from, double to, TimeSpan duration,
            Action<double> apply, Action? completed = null, TopLevel? frameOwner = null)
        {
            apply(to);
            completed?.Invoke();
            return new Done();
        }

        private sealed class Done : IDisposable
        {
            public void Dispose() { }
        }
    }
}

namespace FuFuCode.App.Integration
{
    internal static class MemoryProfile
    {
        public static bool DisableVisualEffects => false;
    }
}
