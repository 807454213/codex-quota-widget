using System;
using CodexQuotaWidget;

internal static class ChatGptLifecycleTests
{
    private static int passed;
    private const string StorePath = @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1027.6604.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe";
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Test(string name, Action action) { action(); passed++; Console.WriteLine("PASS " + name); }

    public static int Main(string[] args)
    {
        try
        {
            Test("recognizes current and updated OpenAI desktop package paths", delegate
            {
                Check(ChatGptHost.IsMainProcess(StorePath, "\"" + StorePath + "\""), "Current package main process should count");
                Check(ChatGptHost.IsMainProcess(StorePath.Replace("26.1027.6604.0", "27.1.1.0"), "ChatGPT.exe --startup"), "Updates must not require hard-coded package versions");
                Check(ChatGptHost.IsMainProcess(@"C:\Users\me\AppData\Local\OpenAI\Codex\app-27\ChatGPT.exe", "ChatGPT.exe"), "Local OpenAI app installs should count");
            });
            Test("orphan Electron helpers never keep widget alive", delegate
            {
                foreach (string kind in new[] { "renderer", "crashpad-handler", "utility", "gpu-process" })
                    Check(!ChatGptHost.IsMainProcess(StorePath, "ChatGPT.exe --type=" + kind), "Helper must not count: " + kind);
                Check(!ChatGptHost.IsMainProcess(StorePath, "ChatGPT.exe \"--type=renderer\""), "Quoted helper flag must not count");
                Check(!ChatGptHost.IsMainProcess(StorePath, "ChatGPT.exe --type renderer"), "Space-separated helper flag must not count");
            });
            Test("CLI and unrelated same-name apps cannot trigger widget", delegate
            {
                Check(!ChatGptHost.IsMainProcess(@"C:\Users\me\AppData\Local\OpenAI\Codex\bin\version\codex.exe", "codex.exe app-server"), "Codex CLI is not the desktop app");
                Check(!ChatGptHost.IsMainProcess(@"C:\Downloads\ChatGPT.exe", "ChatGPT.exe"), "Unrelated names must not match");
                Check(!ChatGptHost.IsMainProcess(StorePath, null), "Missing command metadata is not a verified main process");
            });
            Test("startup and duplicate observations launch exactly once", delegate
            {
                var state = new ChatGptLifecycleState(); var now = DateTimeOffset.UtcNow;
                Check(state.Observe(false, now) == ChatGptLifecycleAction.None, "No app means no launch");
                Check(state.Observe(true, now.AddSeconds(2)) == ChatGptLifecycleAction.StartWidget, "Existing or newly opened app launches widget");
                Check(state.Observe(true, now.AddSeconds(4)) == ChatGptLifecycleAction.None, "Must not reveal or relaunch every poll");
            });
            Test("exit requires continuous four-second absence then rearms", delegate
            {
                var state = new ChatGptLifecycleState(); var now = DateTimeOffset.UtcNow;
                state.Observe(true, now);
                Check(state.Observe(false, now.AddSeconds(2)) == ChatGptLifecycleAction.None, "First absent result must not stop immediately");
                Check(state.Observe(false, now.AddSeconds(5)) == ChatGptLifecycleAction.None, "Three seconds is below grace");
                Check(state.Observe(false, now.AddSeconds(6)) == ChatGptLifecycleAction.StopWidget, "Confirmed exit must stop widget");
                Check(state.Observe(false, now.AddSeconds(8)) == ChatGptLifecycleAction.None, "No repeated stop signals");
                Check(state.Observe(true, now.AddSeconds(10)) == ChatGptLifecycleAction.StartWidget, "Next launch starts widget again");
            });
            Test("short app update gaps preserve hidden or manually closed widget state", delegate
            {
                var state = new ChatGptLifecycleState(); var now = DateTimeOffset.UtcNow;
                state.Observe(true, now); state.Observe(false, now.AddSeconds(2));
                Check(state.Observe(true, now.AddSeconds(4)) == ChatGptLifecycleAction.None, "A short restart must not reopen the widget");
                Check(state.Observe(true, now.AddSeconds(20)) == ChatGptLifecycleAction.None, "Manual exit is respected until a new host session");
            });
            Test("unknown process metadata cannot become an app exit", delegate
            {
                var state = new ChatGptLifecycleState(); var now = DateTimeOffset.UtcNow;
                state.Observe(true, now); state.Observe(false, now.AddSeconds(2));
                Check(state.Observe(null, now.AddSeconds(30)) == ChatGptLifecycleAction.None, "Unknown is not stopped");
                Check(state.Observe(false, now.AddSeconds(32)) == ChatGptLifecycleAction.None, "Unknown must clear absence timer");
                Check(state.Observe(false, now.AddSeconds(36)) == ChatGptLifecycleAction.StopWidget, "Four fresh absent seconds can confirm exit");
            });
            if (args.Length == 1 && args[0] == "--live")
            {
                bool? running = ChatGptHost.IsRunning();
                Check(running.HasValue, "Live process inventory should be readable");
                Console.WriteLine("Read-only live host status: " + running.Value);
            }
            Console.WriteLine("All " + passed + " lifecycle tests passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL after " + passed + " tests: " + error.Message); return 1; }
    }
}
