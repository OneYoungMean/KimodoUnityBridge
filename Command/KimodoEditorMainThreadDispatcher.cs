using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace KimodoUnityBridge.Command
{
    /// <summary>
    /// A small editor-owned queue for continuations that must touch Unity
    /// objects.  Unlike delayCall, the queue is serviced from the persistent
    /// EditorApplication.update hook and can also be pumped by a command that
    /// is already running on the editor thread.
    /// </summary>
    [InitializeOnLoad]
    internal static class KimodoEditorMainThreadDispatcher
    {
        private sealed class WorkItem
        {
            internal Action Action;
            internal TaskCompletionSource<bool> Completion;
        }

        private static readonly ConcurrentQueue<WorkItem> Queue = new ConcurrentQueue<WorkItem>();
        private static int editorThreadId;

        static KimodoEditorMainThreadDispatcher()
        {
            editorThreadId = Thread.CurrentThread.ManagedThreadId;
            EditorApplication.update -= Drain;
            EditorApplication.update += Drain;
            AssemblyReloadEvents.beforeAssemblyReload -= FailPendingWork;
            AssemblyReloadEvents.beforeAssemblyReload += FailPendingWork;
        }

        internal static Task RunAsync(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Queue.Enqueue(new WorkItem { Action = action, Completion = completion });
            // Request a player-loop update for headless/batch callers.  The
            // call is safe to ignore when Unity is already pumping updates.
            if (Thread.CurrentThread.ManagedThreadId == editorThreadId)
            {
                try { EditorApplication.QueuePlayerLoopUpdate(); }
                catch { /* Domain reload or shutdown can invalidate the native call. */ }
            }
            return completion.Task;
        }

        internal static void EnsureInitialized()
        {
            // Accessing this method runs the static constructor on the caller's
            // thread before any worker can enqueue editor work.
        }

        /// <summary>
        /// Execute queued callbacks immediately when the caller is known to be
        /// on the editor thread (for example a CLI command handler).
        /// </summary>
        internal static void Pump()
        {
            if (Thread.CurrentThread.ManagedThreadId != editorThreadId)
                return;
            Drain();
        }

        private static void Drain()
        {
            if (Thread.CurrentThread.ManagedThreadId != editorThreadId)
                return;
            while (Queue.TryDequeue(out WorkItem item))
            {
                try
                {
                    item.Action();
                    item.Completion.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    item.Completion.TrySetException(exception);
                }
            }
        }

        private static void FailPendingWork()
        {
            while (Queue.TryDequeue(out WorkItem item))
            {
                item.Completion.TrySetException(
                    new OperationCanceledException("Unity editor is reloading assemblies."));
            }
        }
    }
}
