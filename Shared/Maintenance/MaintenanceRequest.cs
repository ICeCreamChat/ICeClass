#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using static ICeClass.Maintenance.WindowsInstall;

namespace ICeClass.Maintenance
{
    // Settings and the Windows uninstall entry share the exact same inventory and removal rules.
    internal sealed class MaintenanceRequest
    {
        internal readonly Client[] Clients;
        internal readonly Operation Mode;
        internal const string PipePrefix = "ICeClass.Maintenance.";
        internal const string FinishArgument = "--after-client";
        internal const int ReceiptSize = 34;

        internal MaintenanceRequest(Client[] clients, Operation mode)
        {
            if (clients.Length == 0 || clients.Length > 2 || clients.Select(c => c.IsTeacher).Distinct().Count() != clients.Length ||
                clients.Any(c => !c.Found || (!c.Installed && mode != Operation.Uninstall)) ||
                !Enum.IsDefined(typeof(Operation), mode))
                throw new IOException("请重新检测并选择客户端。");
            Clients = clients.OrderBy(c => c.IsTeacher).ToArray();
            Mode = mode;
        }

        // No paths or deletion instructions are accepted from command-line arguments.
        // The receiving process reconstructs the selection from its own fresh scan.
        internal byte[] Receipt()
        {
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data);
            writer.Write((byte)Mode);
            byte mask = 0;
            foreach (var c in Clients)
            {
                mask |= (byte)(c.IsTeacher ? 2 : 1);
                writer.Write(c.IsTeacher);
                writer.Write(c.Version ?? "");
                writer.Write(c.HasIdentity);
                writer.Write(Description(c));
            }
            using var hash = SHA256.Create();
            return new[] { (byte)Mode, mask }.Concat(hash.ComputeHash(data.ToArray())).ToArray();
        }

        internal static MaintenanceRequest Match(Client[] detected, byte[] receipt)
        {
            const string changed = "程序或本机资料已变化，请重新检测后确认。";
            if (receipt.Length != ReceiptSize || receipt[1] < 1 || receipt[1] > 3) throw new IOException(changed);
            var clients = detected.Where(c => (receipt[1] & (c.IsTeacher ? 2 : 1)) != 0).ToArray();
            var request = new MaintenanceRequest(clients, (Operation)receipt[0]);
            if (!request.Receipt().SequenceEqual(receipt)) throw new IOException(changed);
            return request;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

        internal async Task SendAsync(NamedPipeServerStream pipe, int worker, CancellationToken token)
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != worker)
                throw new IOException("无法核实本机清理程序。");
            await pipe.WriteAsync(Receipt(), 0, ReceiptSize, token).ConfigureAwait(false);
            var ready = new byte[1];
            if (await pipe.ReadAsync(ready, 0, 1, token).ConfigureAwait(false) != 1 || ready[0] != 1)
                throw new IOException("本机状态已变化，请重新检测并确认。");
            await pipe.WriteAsync(new byte[] { 1 }, 0, 1, token).ConfigureAwait(false);
        }

        internal static string Summary(Client client)
        {
            if (client == null) return "正在检测…";
            if (!client.Found) return "未检测到";
            if (client.Installed)
            {
                string state = client.Running ? "正在运行" : "已安装";
                return state + "  ·  " + (client.Programs.Count > 1 ? client.Programs.Count + " 个位置" : client.Version);
            }
            if (!client.HasProfile || client.Missing.Count > 0) return "程序已移除，仍有残留";
            var parts = client.Profile.Replace("登录资料目录", "登录资料").Replace("教室绑定文件", "教室绑定").Split('、');
            return "仅剩" + (parts.Length > 2 ? parts[0] + "等 " + parts.Length + " 项" : string.Join("、", parts));
        }

        internal static string Description(Client client, Operation? mode = null)
        {
            var lines = client.Programs.Select(path => Path.GetDirectoryName(path));
            if (mode == null || mode == Operation.Uninstall)
                lines = lines.Concat(client.Missing.Select(path => "程序已缺失    " + Path.GetDirectoryName(path)));
            if (client.HasProfile && mode != Operation.KeepData)
                lines = lines.Concat(new[] { "本机资料    " + client.Profile });
            return string.Join(Environment.NewLine, lines);
        }

        internal static string ActionName(Operation? mode, bool remnants) =>
            mode == null ? "查看详情" : mode == Operation.KeepData ? "卸载，保留资料" :
            mode == Operation.Reset ? "重置，保留程序" : remnants ? "清除残留" : "彻底卸载";

        internal static string Effect(Operation? mode, bool remnants) =>
            mode == null ? (remnants ? "旧版若能打开，可在运行时重新检测。" : "仅列出本机识别到的位置和资料。") :
            mode == Operation.KeepData ? "移除程序，重装后仍可沿用原登录和绑定。" :
            mode == Operation.Reset ? "保留程序，永久删除本机登录、绑定和未同步记录。" :
            remnants ? "所列残留将永久删除，无法恢复。" : "移除程序，永久删除本机登录、绑定和未同步记录。";

        internal static string ConfirmText(Operation mode, bool remnants) =>
            mode == Operation.Reset ? "确认重置" : remnants ? "确认清除" : "确认卸载";

        internal int Apply(Discovery discovery, Action<string, string> afterExit = null)
        {
            // Own the ordinary clients' single-instance locks from preflight through the last file.
            // Do not ask a classroom to exit on our behalf or terminate an active lesson.
            var locks = Clients.Select(c => new Mutex(false, c.MutexName)).ToArray();
            try
            {
                foreach (var guard in locks)
                {
                    try { if (!guard.WaitOne(0)) throw new IOException("请先保存工作，从系统托盘退出所选客户端，再重试。"); }
                    catch (AbandonedMutexException) { }
                }
                using var current = Process.GetCurrentProcess();
                foreach (var client in Clients)
                {
                    foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ProgramName(client.IsTeacher))))
                        using (process)
                            if (!process.HasExited && process.SessionId == current.SessionId)
                                throw new IOException("请先从托盘退出" + client.Title + "并关闭独立课堂窗口，再重试。");
                }
                RemovalPlan plan;
                // A WebView may release its last file shortly after the owner exits.
                // Only retry preflight, never a deletion.
                for (int attempt = 0; ; attempt++)
                {
                    try { plan = discovery.Prepare(Clients, Mode); break; }
                    catch (IOException e) when (afterExit != null && (e.HResult & 0xffff) == 32 && attempt < 20)
                    { Thread.Sleep(250); }
                }
                if (plan.OwnTool != null && afterExit == null)
                    throw new IOException("请先退出所选客户端。");
                plan.Apply();
                if (plan.OwnTool != null) afterExit(plan.OwnTool, plan.OwnFolder);
                return plan.Count;
            }
            finally
            {
                foreach (var guard in locks)
                {
                    try { guard.ReleaseMutex(); } catch (ApplicationException) { }
                    guard.Dispose();
                }
            }
        }
    }
}
