using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class ReceiveQueueTests
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Type type = Assembly.LoadFrom(args[0]).GetType("dtaq_player.Form1", true);
            using (var form = (Form)Activator.CreateInstance(type))
            {
                // Leave the UI thread unpumped while producers flood the form.
                // The old BeginInvoke-per-message implementation retains every
                // payload outside its nominally bounded pending queue here.
                IntPtr handle = form.Handle;
                MethodInfo receive = type.GetMethod("ReceiveUdpMessage", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo flush = type.GetMethod("FlushPendingMessages", BindingFlags.Instance | BindingFlags.NonPublic);
                var queue = (Queue<string>)Field(type, "_pendingMessages").GetValue(form);
                Task.Run(() =>
                {
                    for (int i = 0; i < 20000; i++) receive.Invoke(form, new object[] { i.ToString() });
                }).GetAwaiter().GetResult();
                Check(queue.Count == 1024, "blocked UI still bounds the receive queue");
                Check(queue.Peek() == (20000 - 1024).ToString(), "overflow preserves the newest messages in order");
                Check((int)Field(type, "_droppedPendingCount").GetValue(form) == 20000 - 1024,
                    "overflow counts dropped messages");
                flush.Invoke(form, null);
                Check(queue.Count == 1024, "loading page retains pending messages");
                Field(type, "_pageReady").SetValue(form, true);
                flush.Invoke(form, null);
                Check(queue.Count == 960 && queue.Peek() == (20000 - 960).ToString(),
                    "one UI batch consumes only 64 messages in FIFO order");
                Parallel.For(0, 10000, i => receive.Invoke(form, new object[] { "concurrent" }));
                Check(queue.Count == 1024, "concurrent producers cannot exceed the limit");
                Application.DoEvents();
                Check(queue.Count == 1024, "receive does not leave per-message UI callbacks");
                type.GetMethod("StopPlayer", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
                Task.Run(() => receive.Invoke(form, new object[] { "after stop" })).GetAwaiter().GetResult();
                Check(queue.Count == 0, "shutdown clears the queue and rejects late arrivals");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static FieldInfo Field(Type type, string name)
    {
        return type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: Receive queue: " + name);
    }
}
