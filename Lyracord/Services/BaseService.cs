using System.Threading;

namespace Unicord.Universal.Services
{
    internal abstract class BaseService<T> where T: BaseService<T>, new()
    {
        private static ThreadLocal<T> _serviceStore
            = new ThreadLocal<T>(() => new T(), true);

        public static T GetForCurrentView()
        {
            var val = _serviceStore.Value;
            if (!val._isInitialised)
            {
                val.Initialise();
            }

            return val;
        }

        public static void Reset()
        {
            // Release window subscriptions on the current UI thread after secondary views close.
            if (_serviceStore.IsValueCreated)
                _serviceStore.Value?.OnReset();
            _serviceStore.Dispose();
            _serviceStore = new ThreadLocal<T>(() => new T(), true);
        }

        protected virtual void OnReset() { }

        protected bool _isInitialised;
        protected virtual void Initialise()
        {
            _isInitialised = true;
        }
    }
}
