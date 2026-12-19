using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using NyaFs.ImageFormat.Plugins.Base;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Ui.Core
{
    public sealed partial class ImageWorkspace
    {
        private readonly List<TftpMapping> _tftpMappings = new List<TftpMapping>();
        private string _tftpDirectory = "";
        private string _tempRoot;

        private static readonly Dictionary<string, Tuple<string, int>> KnownServices =
            new Dictionary<string, Tuple<string, int>>(StringComparer.OrdinalIgnoreCase)
            {
                ["sftp"] = Tuple.Create("SFTP — доступ к открытой ФС", 2222),
                ["nfs"] = Tuple.Create("NFSv3 — монтирование открытой ФС", 2049),
                ["tftp"] = Tuple.Create("TFTP — части образа и файлы", 69)
            };

        public IReadOnlyList<TftpMapping> TftpMappings => _tftpMappings.ToArray();
        public string TftpDirectory => _tftpDirectory;

        public List<ServiceInfo> GetServiceInfos()
        {
            var Result = new List<ServiceInfo>();
            var Plugins = _processor.Plugins.GetServices();
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var Pair in KnownServices)
            {
                var Plugin = Plugins.FirstOrDefault(P => String.Equals(P.Name, Pair.Key, StringComparison.OrdinalIgnoreCase));
                Seen.Add(Pair.Key);
                Result.Add(new ServiceInfo
                {
                    Name = Pair.Key,
                    Title = Pair.Value.Item1,
                    Available = Plugin != null,
                    Running = Plugin?.IsRunning() == true,
                    DefaultPort = Pair.Value.Item2
                });
            }

            foreach (var Plugin in Plugins)
            {
                if (!Seen.Add(Plugin.Name))
                    continue;
                Result.Add(new ServiceInfo
                {
                    Name = Plugin.Name,
                    Title = Plugin.ServiceName,
                    Available = true,
                    Running = Plugin.IsRunning(),
                    DefaultPort = 0
                });
            }

            return Result;
        }

        private ServicePlugin GetServicePlugin(string Name)
        {
            if (String.IsNullOrWhiteSpace(Name))
                return null;
            return _processor.Plugins.GetServices()
                .FirstOrDefault(P => String.Equals(P.Name, Name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Start one of the loaded service plugins (sftp, nfs, tftp, ...).</summary>
        public OperationResult StartService(ServiceRequest Request)
        {
            ThrowIfDisposed();
            if (Request == null || String.IsNullOrWhiteSpace(Request.Name))
                return OperationResult.Fail("Не указан сервис");
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");

            var Plugin = GetServicePlugin(Request.Name);
            if (Plugin == null)
                return OperationResult.Fail($"Плагин сервиса '{Request.Name}' не загружен (нужен NyaFs{Request.Name.ToUpperInvariant()}.dll в каталоге plugins)");
            if (Plugin.IsRunning())
                return OperationResult.Fail($"Сервис '{Request.Name}' уже запущен");

            var Name = Request.Name.ToLowerInvariant();
            if (Name == "tftp")
            {
                if (Request.Port <= 0) Request.Port = 69;
                var Probe = ProbeUdp(Request.Port, "TFTP");
                if (Probe != null) return OperationResult.Fail(Probe);
                if (!String.IsNullOrWhiteSpace(Request.Directory))
                {
                    if (!Directory.Exists(Request.Directory))
                        return OperationResult.Fail($"Каталог для TFTP не найден: {Request.Directory}");
                    Plugin.SetOption("dir", Request.Directory);
                    _tftpDirectory = Path.GetFullPath(Request.Directory);
                }
                Plugin.SetOption("port", Request.Port.ToString());
            }
            else if (Name == "sftp")
            {
                if (Request.Port <= 0) Request.Port = 2222;
                var Probe = ProbeTcp(Request.Port, "SFTP");
                if (Probe != null) return OperationResult.Fail(Probe);
                Plugin.SetOption("port", Request.Port.ToString());
            }
            else if (Name == "nfs")
            {
                if (Request.Port <= 0) Request.Port = 2049;
                if (Request.MountPort <= 0) Request.MountPort = 20048;
                var Errors = new List<string>();
                Errors.Add(ProbeTcp(Request.Port, "NFS/TCP"));
                Errors.Add(ProbeUdp(Request.Port, "NFS/UDP"));
                Errors.Add(ProbeTcp(Request.MountPort, "MOUNT/TCP"));
                Errors.Add(ProbeUdp(Request.MountPort, "MOUNT/UDP"));
                if (Request.PortmapPort > 0)
                {
                    Errors.Add(ProbeTcp(Request.PortmapPort, "PORTMAP/TCP"));
                    Errors.Add(ProbeUdp(Request.PortmapPort, "PORTMAP/UDP"));
                }
                var FirstError = Errors.FirstOrDefault(E => E != null);
                if (FirstError != null) return OperationResult.Fail(FirstError);
                Plugin.SetOption("port", Request.Port.ToString());
                Plugin.SetOption("mountport", Request.MountPort.ToString());
                Plugin.SetOption("portmap", Math.Max(0, Request.PortmapPort).ToString());
            }
            else
            {
                if (Request.Port > 0)
                    Plugin.SetOption("port", Request.Port.ToString());
            }

            try
            {
                Plugin.Run(_processor);
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось запустить сервис '{Request.Name}': {E.Message}");
            }

            var Text = $"Сервис '{Plugin.ServiceName}' запущен (порт {Request.Port})";
            WriteLog(Text);
            Notify();
            return OperationResult.Ok(Text);
        }

        public OperationResult StopService(string Name)
        {
            ThrowIfDisposed();
            var Plugin = GetServicePlugin(Name);
            if (Plugin == null)
                return OperationResult.Fail($"Плагин сервиса '{Name}' не загружен");
            if (!Plugin.IsRunning())
                return OperationResult.Fail($"Сервис '{Name}' не запущен");

            try
            {
                Plugin.Stop();
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось остановить сервис '{Name}': {E.Message}");
            }

            var Text = $"Сервис '{Plugin.ServiceName}' остановлен";
            WriteLog(Text);
            Notify();
            return OperationResult.Ok(Text);
        }

        private void StopAllServicesInternal()
        {
            foreach (var Plugin in _processor.Plugins.GetServices())
            {
                try
                {
                    if (Plugin.IsRunning())
                        Plugin.Stop();
                }
                catch
                {
                    // keep shutting down other services
                }
            }
        }

        private static string ProbeTcp(int Port, string Label)
        {
            if (Port <= 0) return null;
            TcpListener Listener = null;
            try
            {
                Listener = new TcpListener(IPAddress.Any, Port);
                Listener.Start();
                return null;
            }
            catch (Exception E)
            {
                return $"TCP-порт {Port} ({Label}) недоступен: {E.Message}";
            }
            finally
            {
                try { Listener?.Stop(); } catch { }
            }
        }

        private static string ProbeUdp(int Port, string Label)
        {
            if (Port <= 0) return null;
            UdpClient Client = null;
            try
            {
                Client = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
                return null;
            }
            catch (Exception E)
            {
                return $"UDP-порт {Port} ({Label}) недоступен: {E.Message}";
            }
            finally
            {
                try { Client?.Dispose(); } catch { }
            }
        }

        // ------------------------------------------------------------------ TFTP image mappings

        public OperationResult SetTftpDirectory(string DirectoryPath)
        {
            ThrowIfDisposed();
            if (String.IsNullOrWhiteSpace(DirectoryPath) || !Directory.Exists(DirectoryPath))
                return OperationResult.Fail("Каталог TFTP не найден");
            try
            {
                _tftpDirectory = Path.GetFullPath(DirectoryPath);
                GetServicePlugin("tftp")?.SetOption("dir", _tftpDirectory);
                Notify();
                return OperationResult.Ok($"Каталог TFTP: {_tftpDirectory}");
            }
            catch (Exception E)
            {
                return OperationResult.Fail($"Не удалось задать каталог TFTP: {E.Message}");
            }
        }

        /// <summary>Register a TFTP file: source is a local path or loaded:fs[:format], loaded:kernel or loaded:dtb.</summary>
        public OperationResult AddTftpMapping(string name, string source)
        {
            ThrowIfDisposed();
            if (!IsValidName(name, out var NameError))
                return OperationResult.Fail(NameError);
            if (String.IsNullOrWhiteSpace(source))
                return OperationResult.Fail("Не указан источник для TFTP");

            var Plugin = GetServicePlugin("tftp");
            if (Plugin == null)
                return OperationResult.Fail("Плагин сервиса 'tftp' не загружен");

            // The plugin reports invalid values only via NyaFs.Log, so validate the common
            // forms here before registering the mapping.
            var Source = source.Trim();
            if (!Source.StartsWith("loaded:", StringComparison.OrdinalIgnoreCase) && !File.Exists(Source))
                return OperationResult.Fail($"Файл-источник не найден: {Source}");
            if (Source.StartsWith("loaded:", StringComparison.OrdinalIgnoreCase))
            {
                var Parts = Source.Substring("loaded:".Length).Split(new[] { ':' }, 2);
                var Component = Parts[0].ToLowerInvariant();
                if ((Component != "fs") && (Component != "kernel") && (Component != "dtb"))
                    return OperationResult.Fail("Источник loaded: должен быть fs, kernel или dtb");
            }

            Plugin.SetOption("image", $"{name}={Source}");
            var Existing = _tftpMappings.FirstOrDefault(M => String.Equals(M.Name, name, StringComparison.OrdinalIgnoreCase));
            if (Existing != null)
            {
                Existing.Source = Source;
                Existing.Description = DescribeTftpSource(Source);
            }
            else
            {
                _tftpMappings.Add(new TftpMapping { Name = name, Source = Source, Description = DescribeTftpSource(Source) });
            }

            Notify();
            return OperationResult.Ok($"TFTP: {name} → {DescribeTftpSource(Source)}");
        }

        /// <summary>Expose a node of the current image over TFTP by exporting its raw blob to a temp file.</summary>
        public OperationResult AddTftpNodeMapping(string name, string nodePath)
        {
            ThrowIfDisposed();
            if (!HasImage)
                return OperationResult.Fail("Образ не открыт");
            if (!IsValidName(name, out var NameError))
                return OperationResult.Fail(NameError);

            string Source;
            if (String.IsNullOrEmpty(nodePath))
            {
                Source = _imagePath;
            }
            else
            {
                try
                {
                    EnsureTempRoot();
                    var Safe = String.Concat(name.Select(C => Char.IsLetterOrDigit(C) || (C == '.') || (C == '-') || (C == '_') ? C : '_'));
                    Source = Path.Combine(_tempRoot, $"tftp-{Safe}.bin");
                    var Res = ExportNode(nodePath, Source);
                    if (!Res.Success)
                        return Res;
                }
                catch (Exception E)
                {
                    return OperationResult.Fail($"Не удалось подготовить файл для TFTP: {E.Message}");
                }
            }

            return AddTftpMapping(name, Source);
        }

        public OperationResult RemoveTftpMapping(string name)
        {
            ThrowIfDisposed();
            var Mapping = _tftpMappings.FirstOrDefault(M => String.Equals(M.Name, name, StringComparison.OrdinalIgnoreCase));
            if (Mapping == null)
                return OperationResult.Fail($"TFTP-раздача '{name}' не найдена");

            RemoveTftpMappingInternal(name);
            var Removed = _tftpMappings.RemoveAll(M => String.Equals(M.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
            Notify();
            return OperationResult.Ok(Removed ? $"TFTP-раздача '{name}' удалена" : "Раздача не найдена");
        }

        private void RemoveTftpMappingInternal(string Name)
        {
            var Plugin = GetServicePlugin("tftp");
            if (Plugin == null)
                return;
            try
            {
                // NyaFsTftp keeps its map in an internal static class; the service plugin
                // exposes add/set but not remove, so call the map's Remove method directly.
                var MapType = Plugin.GetType().Assembly.GetType("NyaFsTftp.TftpImageMap");
                var Method = MapType?.GetMethod("Remove", BindingFlags.Public | BindingFlags.Static);
                Method?.Invoke(null, new object[] { Name });
            }
            catch
            {
                // best effort
            }
        }

        private void ClearTftpMappingsInternal()
        {
            foreach (var Mapping in _tftpMappings.ToArray())
                RemoveTftpMappingInternal(Mapping.Name);
            _tftpMappings.Clear();
        }

        private static string DescribeTftpSource(string Source)
        {
            if (Source.StartsWith("loaded:", StringComparison.OrdinalIgnoreCase))
                return Source;
            try { return "файл: " + Path.GetFileName(Source); }
            catch { return Source; }
        }

        // ------------------------------------------------------------------ temp files

        private void EnsureTempRoot()
        {
            if (!String.IsNullOrEmpty(_tempRoot) && Directory.Exists(_tempRoot))
                return;
            _tempRoot = Path.Combine(Path.GetTempPath(), "NyaImageTool.Gui", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        private void ClearTemporaryFiles()
        {
            if (String.IsNullOrEmpty(_tempRoot))
                return;

            // Drop TFTP mappings that pointed to files inside the temp directory.
            foreach (var Mapping in _tftpMappings.Where(M => M.Source.StartsWith(_tempRoot, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                RemoveTftpMappingInternal(Mapping.Name);
                _tftpMappings.Remove(Mapping);
            }

            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
            _tempRoot = null;
        }
    }
}
