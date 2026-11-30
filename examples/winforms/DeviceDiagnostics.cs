using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Lw.PPOCR.VulkanDemo {
    internal static class DeviceDiagnostics {
        private const string NvidiaQuery = "--query-gpu=index,name,driver_version,driver_model.current,driver_model.pending --format=csv,noheader";

        internal static bool IsVulkanDiscoveryError(Exception error) {
            return error.Message.IndexOf("enumerate device", StringComparison.OrdinalIgnoreCase) >= 0 ||
                error.Message.IndexOf("vkCreateInstance", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static string Collect() {
            var report = new StringBuilder();
            report.AppendLine("Vulkan GPU 诊断");
            report.AppendLine("Windows 内部版本：" + WindowsBuild() + " · 进程 " + (IntPtr.Size * 8) + " 位");
            bool vulkanAvailable = false;
            try {
                var devices = Native.Devices();
                vulkanAvailable = devices.Count != 0;
                report.AppendLine("Vulkan 枚举设备数：" + devices.Count);
                foreach (var device in devices) report.AppendLine("  " + device);
            } catch (Exception error) {
                report.AppendLine("Vulkan 枚举失败：" + error.Message);
            }
            AppendLoader(report);

            report.AppendLine();
            string nvidiaOutput = ReadNvidiaStatus(report);
            bool tcc = HasCurrentTcc(nvidiaOutput);
            if (tcc) {
                report.AppendLine("检测到 NVIDIA GPU 当前处于 TCC。CUDA 可用时，Windows Vulkan 仍可能枚举不到该卡。");
                report.AppendLine("如需 Vulkan，请核对该 GPU 的 WDDM 和 NVIDIA vGPU 驱动及许可。切换与重启由管理员在维护窗口处理。");
            }
            if (!vulkanAvailable) {
                report.AppendLine("请在运行本程序的同一账号和会话执行 vulkaninfo --summary，确认目标 GPU 能被系统枚举。");
                report.AppendLine("系统也枚举失败时，检查 Vulkan Loader 和厂商驱动。系统能枚举而程序失败时，比对程序实际加载的 Loader。");
            }
            return report.ToString();
        }

        internal static bool HasCurrentTcc(string csv) {
            foreach (string row in csv.Split(new[] {'\r', '\n'}, StringSplitOptions.RemoveEmptyEntries)) {
                string[] fields = row.Split(',');
                int index;
                if (fields.Length >= 5 && int.TryParse(fields[0].Trim(), out index) &&
                    string.Equals(fields[fields.Length - 2].Trim(), "TCC", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string WindowsBuild() {
            try {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) {
                    if (key == null) return "未知";
                    var build = key.GetValue("CurrentBuildNumber");
                    if (build == null) return "未知";
                    var revision = key.GetValue("UBR");
                    return build.ToString() + (revision == null ? "" : "." + revision);
                }
            } catch (Exception) { return "未知"; }
        }

        private static void AppendLoader(StringBuilder report) {
            try {
                using (var process = Process.GetCurrentProcess()) {
                    foreach (ProcessModule module in process.Modules) {
                        if (!string.Equals(module.ModuleName, "vulkan-1.dll", StringComparison.OrdinalIgnoreCase)) continue;
                        string folder = Path.GetDirectoryName(module.FileName);
                        string origin = string.Equals(folder, Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) ? "系统目录" :
                            string.Equals(folder, AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ? "程序目录" : "其他目录";
                        report.AppendLine("已载入 Vulkan Loader：vulkan-1.dll · " + origin + " · " + module.FileVersionInfo.FileVersion);
                        return;
                    }
                }
                report.AppendLine("未观察到已载入的 vulkan-1.dll。");
            } catch (Exception) {
                report.AppendLine("无法读取当前进程的 Vulkan Loader 信息。");
            }
        }

        private static string ReadNvidiaStatus(StringBuilder report) {
            string[] candidates = {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe")
            };
            string executable = Array.Find(candidates, File.Exists);
            if (executable == null) {
                report.AppendLine("NVIDIA 驱动模式未知。标准目录中没有 nvidia-smi.exe。");
                return "";
            }
            var output = new StringBuilder();
            var errors = new StringBuilder();
            try {
                using (var process = new Process()) {
                    process.StartInfo = new ProcessStartInfo(executable, NvidiaQuery) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    process.OutputDataReceived += (sender, e) => AppendLine(output, e.Data);
                    process.ErrorDataReceived += (sender, e) => AppendLine(errors, e.Data);
                    if (!process.Start()) throw new InvalidOperationException("nvidia-smi.exe 启动失败。");
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(4000)) {
                        if (!process.HasExited) process.Kill();
                        process.WaitForExit(1000);
                        report.AppendLine("NVIDIA 驱动模式未知。nvidia-smi 查询超时。");
                        return "";
                    }
                    process.WaitForExit();
                    if (process.ExitCode != 0) {
                        report.AppendLine("NVIDIA 驱动模式未知。nvidia-smi 退出码：" + process.ExitCode);
                        report.AppendLine(errors.Length == 0 ? output.ToString() : errors.ToString());
                        return "";
                    }
                }
            } catch (Exception error) {
                report.AppendLine("NVIDIA 驱动模式未知：" + error.Message);
                return "";
            }
            string data = output.ToString();
            if (data.Length == 0) {
                report.AppendLine("NVIDIA 驱动模式未知。nvidia-smi 查询未返回设备记录。");
                return "";
            }
            report.AppendLine("NVIDIA GPU 编号，名称，驱动版本，当前模式，下次重启模式");
            report.AppendLine("nvidia-smi 与 Vulkan 的 GPU 编号独立枚举。");
            report.Append(data);
            return data;
        }

        private static void AppendLine(StringBuilder buffer, string value) {
            const int maximum = 4096;
            if (value == null || buffer.Length >= maximum) return;
            buffer.Append(value, 0, Math.Min(value.Length, maximum - buffer.Length));
            buffer.AppendLine();
        }
    }
}
