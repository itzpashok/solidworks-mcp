using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace SolidworksExecution.Infrastructure
{
    /// <summary>
    /// Win32 COM IMessageFilter registered on our dedicated STA thread so transient
    /// SERVERCALL_RETRYLATER / RPC_E_CALL_REJECTED responses from a busy SolidWorks
    /// instance are transparently retried instead of aborting tool calls.
    /// </summary>
    internal sealed class SolidWorksMessageFilter : SolidWorksMessageFilter.IOleMessageFilter, IDisposable
    {
        [ComImport, Guid("00000016-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IOleMessageFilter
        {
            [PreserveSig]
            int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);

            [PreserveSig]
            int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);

            [PreserveSig]
            int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
        }

        [DllImport("ole32.dll")]
        private static extern int CoRegisterMessageFilter(IOleMessageFilter newFilter, out IOleMessageFilter oldFilter);

        private IOleMessageFilter _oldFilter;
        private bool _registered;

        public static SolidWorksMessageFilter Register()
        {
            var f = new SolidWorksMessageFilter();
            try
            {
                int hr = CoRegisterMessageFilter(f, out f._oldFilter);
                f._registered = (hr == 0);
            }
            catch { f._registered = false; }
            return f;
        }

        public void Dispose()
        {
            if (!_registered) return;
            try
            {
                IOleMessageFilter dummy;
                CoRegisterMessageFilter(_oldFilter, out dummy);
            }
            catch { }
            _registered = false;
        }

        int IOleMessageFilter.HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo)
        {
            return 0; // SERVERCALL_ISHANDLED
        }

        int IOleMessageFilter.RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType)
        {
            // 2 == SERVERCALL_RETRYLATER: SolidWorks is busy rebuilding / rendering.
            // Retry every 150 ms up to 45 seconds before giving up.
            if (dwRejectType == 2 && dwTickCount < 45000)
                return 150;
            return -1;
        }

        int IOleMessageFilter.MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType)
        {
            return 2; // PENDINGMSG_WAITDEFPROCESS
        }
    }

    /// <summary>
    /// Runs delegates on a single, long-lived, dedicated STA thread with Win32 IMessageFilter.
    /// </summary>
    public sealed class StaExecutor
    {
        public static readonly StaExecutor Instance = new StaExecutor();

        private readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();

        private StaExecutor()
        {
            var thread = new Thread(Worker)
            {
                IsBackground = true,
                Name = "SolidWorksStaThread"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void Worker()
        {
            using (SolidWorksMessageFilter.Register())
            {
                foreach (var work in _queue.GetConsumingEnumerable())
                    work();
            }
        }

        /// <summary>Marshal <paramref name="func"/> onto the STA thread and block until it returns.</summary>
        public T Run<T>(Func<T> func)
        {
            T result = default(T);
            Exception captured = null;
            using (var done = new ManualResetEventSlim(false))
            {
                _queue.Add(() =>
                {
                    try { result = func(); }
                    catch (Exception ex) { captured = ex; }
                    finally { done.Set(); }
                });
                done.Wait();
            }
            if (captured != null)
                throw new InvalidOperationException("STA execution failed: " + captured.Message, captured);
            return result;
        }
    }
}
