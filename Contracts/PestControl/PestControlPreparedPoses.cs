using System;

namespace Y4NGZCompany.Contracts.PestControl
{
    /// <summary>
    /// The trap site's authored poses resolved ahead of the landed build, for the generation they
    /// were resolved on. A prepared value may be null (a flow with no pest records) and still counts
    /// as prepared. The hand-over is one-shot; a take for any other key resolves now.
    /// </summary>
    internal sealed class PestControlPreparedPoses<TKey, TPoses> where TKey : class
    {
        private TKey _key;
        private TPoses _poses;

        internal void Prepare(TKey key, TPoses poses)
        {
            _key = key;
            _poses = poses;
        }

        /// <summary>The prepared poses when they were prepared for <paramref name="currentKey"/>, else <paramref name="resolve"/>'s result. Clears either way.</summary>
        internal TPoses TakeOrResolve(TKey currentKey, Func<TPoses> resolve, out bool prepared)
        {
            TPoses poses = _poses;
            prepared = _key != null && ReferenceEquals(_key, currentKey);
            Clear();
            return prepared ? poses : resolve();
        }

        internal void Clear()
        {
            _key = null;
            _poses = default;
        }
    }
}
