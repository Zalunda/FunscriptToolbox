using System;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// A lock held by a work, that it can let go while it's paused and take back before it goes on (see
    /// SubtitleGeneratorContext.PauseFreeWorkIfRequested): 'take' is called to get it (it can wait). Disposed: released if it's held.
    /// </summary>
    internal sealed class ReleasableLock : IDisposable
    {
        private readonly Func<IDisposable> r_take;
        private IDisposable m_held;

        /// <param name="take">Takes the lock (ex. ResourceLock.Acquire): called now, and again by Take after a Release.</param>
        public ReleasableLock(Func<IDisposable> take)
        {
            r_take = take;
            m_held = take();
        }

        public bool IsHeld => m_held != null;

        public void Release()
        {
            m_held?.Dispose();
            m_held = null;
        }

        public void Take()
        {
            m_held ??= r_take();
        }

        public void Dispose() => Release();
    }
}
