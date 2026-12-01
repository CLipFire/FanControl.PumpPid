using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FanControl.PumpPid
{
    public enum PidEventCategory
    {
        BumplessMode,
        SettlingTime,
        RangeClamp,
        ConfigChange,
        SensorFault
    }

    /// <summary>
    /// Потокобезопасный логгер событий PID-регулятора с атомарным кросс-сессионным дописыванием
    /// (FILE_APPEND_DATA + FileShare.ReadWrite|Delete), ретрай-ротацией (> 512 КБ) и защитой от дублей [CONFIG_CHANGE].
    /// Используется совместно библиотекой плагина (FanControl.PumpPid.dll) и конфигуратором (PumpPidConfigurator.exe).
    /// </summary>
    public sealed class PumpPidEventLogger
    {
        public const long MaxLogFileBytes = 524288; // 512 KB

        private const uint FileAppendData = 0x0004;
        private const uint SynchronizeAccess = 0x00100000;
        private const uint ShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
        private const uint OpenAlwaysDisposition = 4;
        private const uint FileAttributeNormalFlag = 0x80;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        private readonly Action<string> _pluginLogSink;
        private readonly string _logFilePath;
        private readonly object _fileLock = new object();
        private bool _enableFileLogging = true;

        public bool EnableFileLogging
        {
            get { return _enableFileLogging; }
            set { _enableFileLogging = value; }
        }

        public PumpPidEventLogger(Action<string> pluginLogSink, string logFilePath, bool enableFileLogging)
        {
            _pluginLogSink = pluginLogSink;
            _logFilePath = logFilePath;
            _enableFileLogging = enableFileLogging;
        }

        public void LogEvent(PidEventCategory category, string message)
        {
            string tag = "PID_EVENT";
            if (category == PidEventCategory.BumplessMode) tag = "MODE_BUMPLESS";
            else if (category == PidEventCategory.SettlingTime) tag = "SETTLING_TIME";
            else if (category == PidEventCategory.RangeClamp) tag = "RANGE_CLAMP";
            else if (category == PidEventCategory.ConfigChange) tag = "CONFIG_CHANGE";
            else if (category == PidEventCategory.SensorFault) tag = "SENSOR_FAULT";

            try
            {
                if (_pluginLogSink != null)
                {
                    _pluginLogSink("[PumpPID][" + tag + "] " + message);
                }
            }
            catch
            {
            }

            if (!_enableFileLogging || string.IsNullOrEmpty(_logFilePath))
                return;

            try
            {
                string payload = "[" + tag + "] " + message;
                string line = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd HH:mm:ss.fff} {1}{2}",
                    DateTime.Now,
                    payload,
                    Environment.NewLine);

                lock (_fileLock)
                {
                    if (category == PidEventCategory.ConfigChange && IsDuplicateLastConfigChange(_logFilePath, payload))
                    {
                        return;
                    }

                    TryRotateLogFileIfNeeded(_logFilePath);
                    AppendTextSharedWithRetry(_logFilePath, line);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Дописывает строку в конец файла атомарно, в том числе при одновременной записи из другой сессии
        /// (служба FanControl.Service в Session 0 и PumpPidConfigurator.exe в Session 1).
        /// Хэндл открывается с FILE_APPEND_DATA: ОС сама дописывает данные в конец файла, поэтому устаревшее
        /// смещение не может затереть чужую строку (в отличие от FileMode.Append, который запоминает позицию
        /// на момент открытия и пишет по ней).
        /// </summary>
        private static void AppendTextSharedWithRetry(string logFilePath, string line)
        {
            byte[] data = Encoding.UTF8.GetBytes(line);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    using (SafeFileHandle handle = CreateFileW(
                        logFilePath,
                        FileAppendData | SynchronizeAccess,
                        ShareReadWriteDelete,
                        IntPtr.Zero,
                        OpenAlwaysDisposition,
                        FileAttributeNormalFlag,
                        IntPtr.Zero))
                    {
                        if (handle.IsInvalid)
                        {
                            throw new IOException("CreateFile failed with Win32 error " +
                                Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture));
                        }

                        using (FileStream fs = new FileStream(handle, FileAccess.Write, 4096, false))
                        {
                            fs.Write(data, 0, data.Length);
                            fs.Flush();
                        }
                    }
                    return;
                }
                catch
                {
                    Thread.Sleep(20);
                }
            }
        }

        private static void TryRotateLogFileIfNeeded(string logFilePath)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!File.Exists(logFilePath))
                        return;

                    FileInfo fi = new FileInfo(logFilePath);
                    if (fi.Length <= MaxLogFileBytes)
                        return;

                    string oldPath = logFilePath + ".old";
                    if (File.Exists(oldPath))
                    {
                        File.Delete(oldPath);
                    }
                    File.Move(logFilePath, oldPath);
                    return;
                }
                catch
                {
                    Thread.Sleep(25);
                }
            }
        }

        /// <summary>
        /// Предотвращает дублирование записи [CONFIG_CHANGE], когда конфигуратор PumpPidConfigurator.exe
        /// уже записал изменение в PumpPidEvents.log, а спустя ~200 мс плагин в FanControl подхватил тот же файл по FileSystemWatcher.
        /// </summary>
        private static bool IsDuplicateLastConfigChange(string logFilePath, string payload)
        {
            try
            {
                if (!File.Exists(logFilePath))
                    return false;

                using (FileStream fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length == 0)
                        return false;

                    int readBytes = (int)Math.Min(2048L, fs.Length);
                    fs.Seek(-readBytes, SeekOrigin.End);
                    byte[] buffer = new byte[readBytes];
                    int totalRead = 0;
                    while (totalRead < readBytes)
                    {
                        int n = fs.Read(buffer, totalRead, readBytes - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                    }

                    string tail = Encoding.UTF8.GetString(buffer, 0, totalRead).TrimEnd('\r', '\n', ' ');
                    if (string.IsNullOrEmpty(tail))
                        return false;

                    int lastNewLine = tail.LastIndexOf('\n');
                    string lastLine = (lastNewLine >= 0) ? tail.Substring(lastNewLine + 1).Trim() : tail.Trim();
                    return lastLine.EndsWith(payload, StringComparison.Ordinal);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}