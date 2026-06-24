using System;
using Autodesk.Revit.UI;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RevitAiAssistant.API
{
    // A generic external event handler to run code on Revit's main thread
    public class RevitEventHandler : IExternalEventHandler
    {
        private readonly Queue<QueuedRevitAction> _queue = new Queue<QueuedRevitAction>();
        private readonly object _lock = new object();

        private class QueuedRevitAction
        {
            public Action<UIApplication> Action { get; set; }
            public TaskCompletionSource<bool> Completion { get; set; }
        }

        public void Execute(UIApplication app)
        {
            QueuedRevitAction workItem = null;

            lock (_lock)
            {
                if (_queue.Count > 0)
                    workItem = _queue.Dequeue();
            }

            if (workItem == null)
                return;

            try
            {
                workItem.Action(app);
                workItem.Completion.SetResult(true);
            }
            catch (Exception ex)
            {
                workItem.Completion.SetException(ex);
            }
            finally
            {
                bool hasMoreWork;
                lock (_lock)
                {
                    hasMoreWork = _queue.Count > 0;
                }

                if (hasMoreWork)
                    RevitEvent.Raise();
            }
        }

        public string GetName()
        {
            return "Revit AI Assistant Event Handler";
        }

        public Task RunAsync(Action<UIApplication> action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            var workItem = new QueuedRevitAction
            {
                Action = action,
                Completion = new TaskCompletionSource<bool>()
            };

            lock (_lock)
            {
                _queue.Enqueue(workItem);
            }

            RevitEvent.Raise();
            return workItem.Completion.Task;
        }
    }

    public static class RevitEvent
    {
        private static ExternalEvent _externalEvent;
        private static RevitEventHandler _handler;

        public static void Initialize()
        {
            if (_externalEvent == null)
            {
                _handler = new RevitEventHandler();
                _externalEvent = ExternalEvent.Create(_handler);
            }
        }

        public static void Raise()
        {
            _externalEvent?.Raise();
        }

        public static Task RunAsync(Action<UIApplication> action)
        {
            if (_handler == null)
                throw new InvalidOperationException("RevitEvent is not initialized. Call Initialize() during OnStartup or Execute.");

            return _handler.RunAsync(action);
        }
    }
}
