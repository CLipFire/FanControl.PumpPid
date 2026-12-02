using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FanControl.Plugins;

namespace FanControl.PumpPid
{
    internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

        public new bool Equals(object? x, object? y)
        {
            return ReferenceEquals(x, y);
        }

        public int GetHashCode(object obj)
        {
            return RuntimeHelpers.GetHashCode(obj);
        }
    }

    internal sealed class SensorSourceBinding
    {
        public object Target { get; set; } = null!;
        public PropertyInfo ValueProp { get; set; } = null!;
        public bool HasHardwareSensorType { get; set; }
        public float? LastValue { get; set; }
        public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastChangedUtc { get; set; } = DateTime.MinValue;
        public int ChangeCount { get; set; }
        public int LastSeenGeneration { get; set; }

        public DateTime LastActivityUtc => (LastChangedUtc != DateTime.MinValue) ? LastChangedUtc : AddedUtc;

        public float? PollValue(DateTime nowUtc)
        {
            try
            {
                object? raw = ValueProp.GetValue(Target, null);
                if (raw == null) return null;

                float val;
                if (raw is float f)
                {
                    if (float.IsNaN(f) || float.IsInfinity(f)) return null;
                    val = f;
                }
                else if (raw is double d)
                {
                    if (double.IsNaN(d) || double.IsInfinity(d)) return null;
                    val = (float)d;
                }
                else if (raw is int i)
                {
                    val = i;
                }
                else if (!float.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out val) ||
                         float.IsNaN(val) || float.IsInfinity(val))
                {
                    return null;
                }

                if (val < -10f || val > 135f)
                    return null;

                if (LastValue.HasValue && Math.Abs(val - LastValue.Value) > 0.0005f)
                {
                    ChangeCount++;
                    LastChangedUtc = nowUtc;
                }
                LastValue = val;
                return val;
            }
            catch
            {
                return null;
            }
        }
    }

    internal sealed class DiscoveredTempSensor
    {
        public string DedupKey { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsCustom { get; set; }

        private readonly object _bindingsLock = new object();
        private readonly List<SensorSourceBinding> _bindings = new List<SensorSourceBinding>();
        private float? _cachedValue;
        private DateTime _lastPollUtc = DateTime.MinValue;

        public int BindingCount
        {
            get
            {
                lock (_bindingsLock)
                {
                    return _bindings.Count;
                }
            }
        }

        public bool HasBindingInGeneration(int generation)
        {
            lock (_bindingsLock)
            {
                for (int i = 0; i < _bindings.Count; i++)
                {
                    if (_bindings[i].LastSeenGeneration == generation) return true;
                }
                return false;
            }
        }

        public bool HasUnseenBinding(int generation)
        {
            lock (_bindingsLock)
            {
                for (int i = 0; i < _bindings.Count; i++)
                {
                    if (_bindings[i].LastSeenGeneration < generation) return true;
                }
                return false;
            }
        }

        public bool TouchBindingGeneration(object target, PropertyInfo valueProp, bool hasHardwareSensorType, int discoveryGeneration)
        {
            lock (_bindingsLock)
            {
                for (int i = 0; i < _bindings.Count; i++)
                {
                    if (ReferenceEquals(_bindings[i].Target, target))
                    {
                        _bindings[i].ValueProp = valueProp;
                        _bindings[i].LastSeenGeneration = discoveryGeneration;
                        if (hasHardwareSensorType)
                        {
                            _bindings[i].HasHardwareSensorType = true;
                            IsCustom = false;
                        }
                        return true;
                    }
                }
                return false;
            }
        }

        public void AddOrUpdateBinding(
            object target,
            PropertyInfo valueProp,
            bool hasHardwareSensorType,
            string candidateId,
            bool candidateIsCustom,
            int discoveryGeneration,
            DateTime nowUtc)
        {
            lock (_bindingsLock)
            {
                for (int i = 0; i < _bindings.Count; i++)
                {
                    if (ReferenceEquals(_bindings[i].Target, target))
                    {
                        _bindings[i].ValueProp = valueProp;
                        _bindings[i].LastSeenGeneration = discoveryGeneration;
                        if (hasHardwareSensorType) _bindings[i].HasHardwareSensorType = true;
                        return;
                    }
                }

                if (_bindings.Count >= 6)
                {
                    // Сначала вытесняем привязки из прошлых поколений сканирования, затем — с самой старой активностью (LastActivityUtc),
                    // чтобы свежедобавленная привязка (AddedUtc = nowUtc) никогда не вытеснялась ошибочно.
                    int removeIdx = 0;
                    bool bestIsOldGen = false;
                    DateTime oldestActivity = DateTime.MaxValue;
                    for (int i = 0; i < _bindings.Count; i++)
                    {
                        bool isOldGen = _bindings[i].LastSeenGeneration < discoveryGeneration;
                        DateTime activity = _bindings[i].LastActivityUtc;
                        if ((isOldGen && !bestIsOldGen) ||
                            (isOldGen == bestIsOldGen && activity < oldestActivity))
                        {
                            bestIsOldGen = isOldGen;
                            oldestActivity = activity;
                            removeIdx = i;
                        }
                    }
                    _bindings.RemoveAt(removeIdx);
                }

                _bindings.Add(new SensorSourceBinding
                {
                    Target = target,
                    ValueProp = valueProp,
                    HasHardwareSensorType = hasHardwareSensorType,
                    AddedUtc = nowUtc,
                    LastSeenGeneration = discoveryGeneration
                });

                if (hasHardwareSensorType)
                {
                    IsCustom = false;
                }
                if (!string.IsNullOrEmpty(candidateId) && (string.IsNullOrEmpty(Id) || hasHardwareSensorType))
                {
                    Id = candidateId;
                }
            }
        }

        /// <summary>
        /// Удаляет фантомные привязки (исчезнувшие из живого графа FanControl в текущем поколении сканирования)
        /// и зависшие дубликаты (не менявшиеся дольше staleDuplicateSeconds при наличии живой привязки).
        /// </summary>
        public bool PruneStaleBindings(int currentGeneration, DateTime nowUtc, double staleDuplicateSeconds)
        {
            lock (_bindingsLock)
            {
                for (int i = _bindings.Count - 1; i >= 0; i--)
                {
                    if (_bindings[i].LastSeenGeneration < currentGeneration)
                    {
                        _bindings.RemoveAt(i);
                    }
                }

                if (_bindings.Count > 1)
                {
                    bool hasFreshDynamic = false;
                    for (int i = 0; i < _bindings.Count; i++)
                    {
                        if (_bindings[i].ChangeCount > 0 &&
                            (nowUtc - _bindings[i].LastChangedUtc).TotalSeconds <= staleDuplicateSeconds)
                        {
                            hasFreshDynamic = true;
                            break;
                        }
                    }

                    if (hasFreshDynamic)
                    {
                        for (int i = _bindings.Count - 1; i >= 0 && _bindings.Count > 1; i--)
                        {
                            if ((nowUtc - _bindings[i].LastActivityUtc).TotalSeconds > staleDuplicateSeconds)
                            {
                                _bindings.RemoveAt(i);
                            }
                        }
                    }
                }

                if (_bindings.Count == 0)
                {
                    _cachedValue = null;
                    return false;
                }
                return true;
            }
        }

        public float? ReadValue()
        {
            lock (_bindingsLock)
            {
                DateTime nowUtc = DateTime.UtcNow;
                if ((nowUtc - _lastPollUtc).TotalMilliseconds < 120 && _cachedValue.HasValue)
                {
                    return _cachedValue;
                }
                _lastPollUtc = nowUtc;

                SensorSourceBinding? bestDynamic = null;
                float? bestDynamicVal = null;

                SensorSourceBinding? bestFallback = null;
                float? bestFallbackVal = null;

                for (int i = _bindings.Count - 1; i >= 0; i--)
                {
                    SensorSourceBinding b = _bindings[i];
                    float? v = b.PollValue(nowUtc);
                    if (!v.HasValue)
                        continue;

                    if (b.ChangeCount > 0)
                    {
                        if (bestDynamic == null ||
                            b.LastChangedUtc > bestDynamic.LastChangedUtc ||
                            (b.LastChangedUtc == bestDynamic.LastChangedUtc && b.ChangeCount > bestDynamic.ChangeCount))
                        {
                            bestDynamic = b;
                            bestDynamicVal = v;
                        }
                    }

                    if (bestFallback == null || (b.HasHardwareSensorType && !bestFallback.HasHardwareSensorType))
                    {
                        bestFallback = b;
                        bestFallbackVal = v;
                    }
                }

                _cachedValue = bestDynamicVal ?? bestFallbackVal;
                return _cachedValue;
            }
        }
    }

    /// <summary>
    /// Основной плагин PID-регулятора водяной помпы для FanControl (.NET 4.8 / .NET 8.0 / .NET 10.0).
    /// Автоматически обнаруживает как системные датчики (CPU, GPU, плата), так и все
    /// ПОЛЬЗОВАТЕЛЬСКИЕ датчики FanControl (Time Average, Mix, Offset, File и др.)
    /// и синхронизируется с графическим окном настройки PumpPidConfigurator.exe!
    /// </summary>
    public class PumpPidPlugin : IPlugin2
    {
        private readonly IPluginLogger? _logger;
        private readonly BumplessPidController _pid = new BumplessPidController();
        private PumpPidEventLogger? _eventLogger;
        private PumpPidConfigManager? _configManager;
        private IPluginSensorsContainer? _container;

        private readonly object _discoveryStateLock = new object();
        private readonly Dictionary<string, DiscoveredTempSensor> _sensorRegistry =
            new Dictionary<string, DiscoveredTempSensor>(StringComparer.OrdinalIgnoreCase);
        private volatile List<DiscoveredTempSensor> _discoveredSensors = new List<DiscoveredTempSensor>();
        private int _discoveryInProgress;
        private volatile bool _isClosed;
        private volatile bool _pendingForceRescan;
        private volatile bool _telemetryDirty;
        private int _consecutiveEmptyScans;
        private DateTime _pluginStartUtc = DateTime.UtcNow;
        private DateTime _lastDiscoveryUtc = DateTime.MinValue;
        private DateTime _lastConfigPollUtc = DateTime.MinValue;
        private DateTime _lastTelemetryWriteUtc = DateTime.MinValue;
        private DateTime _lastSeenConfigWriteUtc = DateTime.MinValue;
        private DateTime? _sensorLostSinceUtc;
        private bool _isSensorLost;
        private bool _hadValidSensorSinceStart;
        private int _discoveryGeneration;
        private List<FieldInfo>? _cachedFanControlStaticFields;
        private int _cachedAssemblyCount = -1;
        private string _hostProcessName = "FanControl";
        private bool _isServiceMode;
        private string _configFilePath = string.Empty;
        private string _statusFilePath = string.Empty;
        private string _lastLoggedActiveSensor = string.Empty;
        private int _lastLoggedDiscoveredCount = -1;

        private PumpPidOutputSensor? _pidOutputTempProxy;

        public string Name => "Pump Bumpless PID Controller";

        public PumpPidPlugin()
        {
        }

        public PumpPidPlugin(IPluginLogger logger)
        {
            _logger = logger;
        }

        public void Initialize()
        {
            try
            {
                InitializeCore();
            }
            catch (Exception ex)
            {
                try { _logger?.Log($"[PumpPID] Initialize error: {ex}"); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InitializeCore()
        {
            _pluginStartUtc = DateTime.UtcNow;
            _lastDiscoveryUtc = DateTime.MinValue;

            string assemblyLocation = Assembly.GetExecutingAssembly().Location;
            string assemblyDir = !string.IsNullOrEmpty(assemblyLocation)
                ? (Path.GetDirectoryName(assemblyLocation) ?? AppDomain.CurrentDomain.BaseDirectory)
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins");

            _configFilePath = Path.Combine(assemblyDir, "PumpPidConfig.json");
            string logPath = Path.Combine(assemblyDir, "PumpPidEvents.log");
            _statusFilePath = Path.Combine(assemblyDir, "PumpPidLiveStatus.json");

            if (File.Exists(_configFilePath))
            {
                try { _lastSeenConfigWriteUtc = File.GetLastWriteTimeUtc(_configFilePath); } catch { }
            }

            _eventLogger = new PumpPidEventLogger(_logger != null ? new Action<string>(_logger.Log) : null, logPath, enableFileLogging: true);
            _configManager = new PumpPidConfigManager(_configFilePath, _eventLogger);
            _configManager.Initialize();

            try
            {
                _hostProcessName = Process.GetCurrentProcess().ProcessName ?? "FanControl";
            }
            catch
            {
                _hostProcessName = "FanControl";
            }
            _isServiceMode = !Environment.UserInteractive ||
                _hostProcessName.IndexOf("Service", StringComparison.OrdinalIgnoreCase) >= 0;

            var cfg = _configManager.Current;
            float startBase = cfg.IsAutoMode ? cfg.SafeOutputPercent : cfg.ManualOutputPercent;
            float startOutput = BumplessPidController.Clamp(startBase, cfg.MinOutputPercent, cfg.MaxOutputPercent);
            _pid.InitializeState(startOutput, cfg);

            _eventLogger.LogEvent(
                PidEventCategory.SettlingTime,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Plugin initialized in {0} ({1} mode). Target sensor: '{2}', Range=[{3:F0}..{4:F0}%], Setpoint={5:F1}°C",
                    _hostProcessName,
                    _isServiceMode ? "Service/Headless" : "Desktop",
                    cfg.SourceSensorId, cfg.MinOutputPercent, cfg.MaxOutputPercent, cfg.SetpointCelsius));
        }

        public void Load(IPluginSensorsContainer _container)
        {
            try
            {
                LoadCore(_container);
            }
            catch (Exception ex)
            {
                try { _logger?.Log($"[PumpPID] Load error: {ex}"); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LoadCore(IPluginSensorsContainer _container)
        {
            _isClosed = false;
            _consecutiveEmptyScans = 0;
            this._container = _container;
            _lastDiscoveryUtc = DateTime.MinValue;
            _configManager?.CheckForExternalUpdates();
            var cfg = _configManager?.Current ?? new PumpPidConfig();
            float initialOut = BumplessPidController.Clamp(cfg.MinOutputPercent, cfg.MinOutputPercent, cfg.MaxOutputPercent);

            // Единственный выходной сигнал PID-регулятора в TempSensors (выбирается как "Источник температуры" в линейной кривой 0..100°C -> 0..100%)
            _pidOutputTempProxy = new PumpPidOutputSensor(
                "pump_pid_output_signal",
                "Pump PID Output (%)",
                initialOut);
            _container.TempSensors.Add(_pidOutputTempProxy);
        }

        public void Update()
        {
            try
            {
                UpdateCore();
            }
            catch (Exception ex)
            {
                try { _logger?.Log($"[PumpPID] Update error: {ex.Message}"); } catch { }
            }
        }

        private void TriggerBackgroundDiscoveryIfDue(DateTime nowUtc, bool forceRescan, int currentSensorCount)
        {
            if (_isClosed)
                return;

            if (forceRescan)
            {
                _pendingForceRescan = true;
            }

            // Экспоненциальный backoff при пустом списке (3 -> 5 -> 10 -> 15 с), чтобы не нагружать службу;
            // при наличии датчиков и потере — 3 с, в штатном режиме — 30 с (или мгновенно по forceRescan).
            double discoveryIntervalSec;
            if (currentSensorCount == 0)
            {
                int emptyRuns = Volatile.Read(ref _consecutiveEmptyScans);
                if (emptyRuns <= 1) discoveryIntervalSec = 3.0;
                else if (emptyRuns == 2) discoveryIntervalSec = 5.0;
                else if (emptyRuns == 3) discoveryIntervalSec = 10.0;
                else discoveryIntervalSec = 15.0;
            }
            else if (_isSensorLost || (nowUtc - _pluginStartUtc).TotalSeconds < 20.0)
            {
                discoveryIntervalSec = 3.0;
            }
            else
            {
                discoveryIntervalSec = 30.0;
            }

            bool due = _pendingForceRescan || (nowUtc - _lastDiscoveryUtc).TotalSeconds >= discoveryIntervalSec;
            if (!due)
                return;

            // Single-flight: фоновый поток сканирования запускается не более одного экземпляра за раз,
            // поэтому Update() никогда не блокируется на 80..120 мс.
            if (Interlocked.CompareExchange(ref _discoveryInProgress, 1, 0) != 0)
                return;

            bool runForce = _pendingForceRescan;
            _pendingForceRescan = false;
            _lastDiscoveryUtc = nowUtc;

            try
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        DiscoverInternalFanControlSensors(runForce);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _discoveryInProgress, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref _discoveryInProgress, 0);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void UpdateCore()
        {
            if (_container == null || _configManager == null || _isClosed)
                return;

            DateTime nowUtc = DateTime.UtcNow;
            bool forceRescan = false;

            // Проверяем, не сохранил ли пользователь новые настройки или не нажал ли "Обновить список" в PumpPidConfigurator.exe
            if ((nowUtc - _lastConfigPollUtc).TotalSeconds >= 0.45)
            {
                _lastConfigPollUtc = nowUtc;
                _configManager.CheckForExternalUpdates();
                if (!string.IsNullOrEmpty(_configFilePath) && File.Exists(_configFilePath))
                {
                    try
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(_configFilePath);
                        if (writeUtc > _lastSeenConfigWriteUtc.AddMilliseconds(50))
                        {
                            _lastSeenConfigWriteUtc = writeUtc;
                            forceRescan = true;
                        }
                    }
                    catch { }
                }
            }

            List<DiscoveredTempSensor> sensorsSnapshot = _discoveredSensors;
            TriggerBackgroundDiscoveryIfDue(nowUtc, forceRescan, sensorsSnapshot.Count);

            var cfg = _configManager.Current;
            float actualTemp = cfg.SetpointCelsius;
            string activeSensorLabel = "Ожидание датчика...";
            bool hasValidTemp = false;

            // Строгий поиск ТОЛЬКО настроенного датчика (без молчаливого переключения на CPU/GPU при потере датчика ОЖ)
            DiscoveredTempSensor? matched = FindMatchingSensor(cfg.SourceSensorId, sensorsSnapshot);
            float? sensorVal = matched?.ReadValue();
            if (matched != null && sensorVal.HasValue)
            {
                hasValidTemp = true;
                actualTemp = sensorVal.Value;
                string prefix = matched.IsCustom ? "[Пользовательский] " : "";
                activeSensorLabel = $"{prefix}{matched.Name} ({matched.Id})";

                if (_isSensorLost)
                {
                    _isSensorLost = false;
                    _sensorLostSinceUtc = null;
                    string recName = matched.IsCustom
                        ? $"[Custom] {matched.Name} ({matched.Id})"
                        : $"{matched.Name} ({matched.Id})";
                    _eventLogger?.LogEvent(
                        PidEventCategory.SensorFault,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Sensor recovered: {0} = {1:F1}°C. Resuming bumpless PID control.",
                            recName,
                            actualTemp));
                }

                _hadValidSensorSinceStart = true;

                if (!string.Equals(_lastLoggedActiveSensor, activeSensorLabel, StringComparison.Ordinal))
                {
                    _lastLoggedActiveSensor = activeSensorLabel;
                    string logSensorName = matched.IsCustom
                        ? $"[Custom] {matched.Name} ({matched.Id})"
                        : $"{matched.Name} ({matched.Id})";
                    _eventLogger?.LogEvent(
                        PidEventCategory.SettlingTime,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Connected temperature sensor: {0} = {1:F1}°C",
                            logSensorName,
                            actualTemp));
                }
            }
            else
            {
                // Резервная проверка _container.TempSensors — строго по настроенному SourceSensorId
                IPluginSensor? containerSensor = _container.TempSensors.FirstOrDefault(s =>
                    s != null &&
                    s != _pidOutputTempProxy &&
                    s.Value.HasValue &&
                    (string.IsNullOrWhiteSpace(cfg.SourceSensorId) ||
                     string.Equals(s.Id, cfg.SourceSensorId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(s.Name, cfg.SourceSensorId, StringComparison.OrdinalIgnoreCase) ||
                     (s.Name != null && s.Name.IndexOf(cfg.SourceSensorId, StringComparison.OrdinalIgnoreCase) >= 0) ||
                     (s.Id != null && s.Id.IndexOf(cfg.SourceSensorId, StringComparison.OrdinalIgnoreCase) >= 0)));

                if (containerSensor != null && containerSensor.Value.HasValue)
                {
                    hasValidTemp = true;
                    actualTemp = containerSensor.Value.Value;
                    activeSensorLabel = $"{containerSensor.Name} ({containerSensor.Id})";
                    _hadValidSensorSinceStart = true;
                    if (_isSensorLost)
                    {
                        _isSensorLost = false;
                        _sensorLostSinceUtc = null;
                        _eventLogger?.LogEvent(
                            PidEventCategory.SensorFault,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Sensor recovered: {0} ({1}) = {2:F1}°C. Resuming bumpless PID control.",
                                containerSensor.Name,
                                containerSensor.Id,
                                actualTemp));
                    }
                }
            }

            float outputPercent;
            if (hasValidTemp)
            {
                _sensorLostSinceUtc = null;
                outputPercent = _pid.Compute(actualTemp, cfg, _eventLogger);
            }
            else
            {
                if (!_sensorLostSinceUtc.HasValue)
                {
                    _sensorLostSinceUtc = nowUtc;
                }

                // Краткая пауза 6 с на первоначальный запуск FanControl, далее — явный безопасный режим SafeOutputPercent (по умолчанию 50 %)
                bool inStartupGrace = !_hadValidSensorSinceStart && (nowUtc - _pluginStartUtc).TotalSeconds < 6.0;
                bool lostLongEnough = (nowUtc - _sensorLostSinceUtc.Value).TotalSeconds >= 3.0;

                if (!inStartupGrace && lostLongEnough)
                {
                    if (!_isSensorLost)
                    {
                        _isSensorLost = true;
                        float safeTarget = BumplessPidController.Clamp(cfg.SafeOutputPercent, cfg.MinOutputPercent, cfg.MaxOutputPercent);
                        _eventLogger?.LogEvent(
                            PidEventCategory.SensorFault,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Sensor lost: '{0}' is unavailable or disappeared. Smoothly ramping pump output to SafeOutputPercent={1:F1}%.",
                                cfg.SourceSensorId,
                                safeTarget));
                    }

                    activeSensorLabel = string.Format(
                        CultureInfo.InvariantCulture,
                        "[SAFE MODE] Sensor lost: {0}",
                        string.IsNullOrWhiteSpace(cfg.SourceSensorId) ? "(none)" : cfg.SourceSensorId);
                    outputPercent = _pid.ComputeSafeFallback(cfg, 5.0f);
                }
                else
                {
                    outputPercent = _pid.HoldOutput();
                }
            }

            _pidOutputTempProxy?.SetOutput(outputPercent);

            if (forceRescan || _telemetryDirty || (nowUtc - _lastTelemetryWriteUtc).TotalSeconds >= 1.0)
            {
                _telemetryDirty = false;
                _lastTelemetryWriteUtc = nowUtc;
                WriteLiveTelemetryStatus(actualTemp, activeSensorLabel, outputPercent, cfg, sensorsSnapshot);
            }
        }

        private static DiscoveredTempSensor? FindMatchingSensor(string requestedKey, List<DiscoveredTempSensor> sensors)
        {
            if (sensors.Count == 0)
                return null;

            if (!string.IsNullOrWhiteSpace(requestedKey))
            {
                // 1. Точное совпадение по Id или Name
                var exact = sensors.FirstOrDefault(s =>
                    (string.Equals(s.Id, requestedKey, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(s.Name, requestedKey, StringComparison.OrdinalIgnoreCase)) &&
                    s.ReadValue().HasValue);
                if (exact != null) return exact;

                // 2. Частичное вхождение в Name или Id
                var partial = sensors.FirstOrDefault(s =>
                    ((s.Name != null && s.Name.IndexOf(requestedKey, StringComparison.OrdinalIgnoreCase) >= 0) ||
                     (s.Id != null && s.Id.IndexOf(requestedKey, StringComparison.OrdinalIgnoreCase) >= 0)) &&
                    s.ReadValue().HasValue);
                if (partial != null) return partial;

                // 3. Точное совпадение по имени после последнего '/' (например "Time/Time Avg CPU max" -> "Time Avg CPU max")
                int slashIdx = requestedKey.LastIndexOf('/');
                if (slashIdx >= 0 && slashIdx < requestedKey.Length - 1)
                {
                    string tailName = requestedKey.Substring(slashIdx + 1).Trim();
                    if (tailName.Length >= 4)
                    {
                        var byTail = sensors.FirstOrDefault(s =>
                            string.Equals(s.Name, tailName, StringComparison.OrdinalIgnoreCase) &&
                            s.ReadValue().HasValue);
                        if (byTail != null) return byTail;
                    }
                }

                // Выбранный пользователем датчик не найден — НЕ подменяем его молча другим датчиком!
                return null;
            }

            // Только если пользователь вообще не указал датчик — выбираем первый подходящий по умолчанию
            var customFirst = sensors.FirstOrDefault(s => s.IsCustom && s.ReadValue().HasValue);
            if (customFirst != null) return customFirst;

            string[] priorityKeywords = new[] { "Core Average", "Time Avg", "Mix", "CPU", "/intelcpu/", "/amdcpu/", "Package", "GPU" };
            foreach (string kw in priorityKeywords)
            {
                var fallback = sensors.FirstOrDefault(s =>
                    ((s.Name != null && s.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) ||
                     (s.Id != null && s.Id.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)) &&
                    s.ReadValue().HasValue);
                if (fallback != null) return fallback;
            }

            return sensors.FirstOrDefault(s => s.ReadValue().HasValue);
        }

        /// <summary>
        /// Проверяет, принадлежит ли тип к визуальному дереву WPF (DispatcherObject / DependencyObject / Window).
        /// Любые такие объекты СТРОГО пропускаются при сканировании из фонового потока, чтобы никогда
        /// не блокировать UI-поток FanControl и не вызывать черное окно при разворачивании из трея!
        /// </summary>
        private static bool IsWpfUiObject(Type type)
        {
            Type? cur = type;
            while (cur != null && cur != typeof(object))
            {
                string fn = cur.FullName ?? string.Empty;
                if (fn == "System.Windows.Window" ||
                    fn == "System.Windows.Media.Visual" ||
                    fn == "System.Windows.DependencyObject" ||
                    fn == "System.Windows.Threading.DispatcherObject")
                {
                    return true;
                }
                cur = cur.BaseType;
            }
            return false;
        }

        private static void EnqueueAppInstanceFields(object appObj, Queue<KeyValuePair<object, string>> queue, HashSet<object> visited)
        {
            Type? cur = appObj.GetType();
            while (cur != null && cur != typeof(object))
            {
                string fn = cur.FullName ?? string.Empty;
                if (fn.StartsWith("System.Windows.", StringComparison.OrdinalIgnoreCase))
                    break;

                FieldInfo[] fields;
                try
                {
                    fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                catch
                {
                    break;
                }

                foreach (FieldInfo f in fields)
                {
                    try
                    {
                        object? child = f.GetValue(appObj);
                        if (child == null) continue;
                        if (child is Delegate del)
                        {
                            EnqueueDelegateTargets(del, f.Name, queue, visited);
                        }
                        else if (!IsSkippableObject(child) && !visited.Contains(child))
                        {
                            queue.Enqueue(new KeyValuePair<object, string>(child, f.Name));
                        }
                    }
                    catch { }
                }

                cur = cur.BaseType;
            }
        }

        private static bool IsSkippableObject(object obj)
        {
            if (obj == null) return true;
            if (obj is string || obj is Delegate || obj is Type || obj is Assembly || obj is MemberInfo ||
                obj is DateTime || obj is DateTimeOffset || obj is TimeSpan || obj is Guid || obj is decimal ||
                obj is IntPtr || obj is UIntPtr || obj is CultureInfo || obj is Encoding)
                return true;
            Type t = obj.GetType();
            if (t.IsPrimitive || t.IsEnum)
                return true;
            if (t.IsArray)
            {
                Type? elem = t.GetElementType();
                if (elem != null && (elem.IsPrimitive || elem.IsEnum || elem == typeof(string)))
                    return true;
            }
            return IsWpfUiObject(t);
        }

        private static void EnqueueDelegateTargets(
            Delegate? del,
            string hint,
            Queue<KeyValuePair<object, string>> queue,
            HashSet<object> visited)
        {
            if (del == null) return;
            try
            {
                Delegate[] list = del.GetInvocationList();
                for (int i = 0; i < list.Length; i++)
                {
                    object? target = list[i]?.Target;
                    if (target != null && !IsSkippableObject(target) && !visited.Contains(target))
                    {
                        queue.Enqueue(new KeyValuePair<object, string>(target, hint));
                    }
                }
            }
            catch
            {
                try
                {
                    object? target = del.Target;
                    if (target != null && !IsSkippableObject(target) && !visited.Contains(target))
                    {
                        queue.Enqueue(new KeyValuePair<object, string>(target, hint));
                    }
                }
                catch { }
            }
        }

        private static void EnqueueStaticFieldsOfType(
            Type? type,
            string hint,
            Queue<KeyValuePair<object, string>> queue,
            HashSet<object> visited)
        {
            if (type == null || type.IsGenericTypeDefinition)
                return;

            try
            {
                FieldInfo[] fields = type.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo sf = fields[i];
                    Type ft = sf.FieldType;
                    if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string))
                        continue;

                    try
                    {
                        object? val = sf.GetValue(null);
                        if (val == null) continue;
                        if (val is Delegate del)
                        {
                            EnqueueDelegateTargets(del, hint, queue, visited);
                        }
                        else if (!IsSkippableObject(val) && !visited.Contains(val))
                        {
                            queue.Enqueue(new KeyValuePair<object, string>(val, hint));
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void EnqueueDelegateFieldsOfObject(
            object? obj,
            string hint,
            Queue<KeyValuePair<object, string>> queue,
            HashSet<object> visited)
        {
            if (obj == null) return;
            try
            {
                Type? cur = obj.GetType();
                int depth = 0;
                while (cur != null && cur != typeof(object) && depth < 6)
                {
                    depth++;
                    FieldInfo[] fields = cur.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < fields.Length; i++)
                    {
                        FieldInfo f = fields[i];
                        try
                        {
                            object? val = f.IsStatic ? f.GetValue(null) : f.GetValue(obj);
                            if (val is Delegate del)
                            {
                                EnqueueDelegateTargets(del, hint, queue, visited);
                            }
                        }
                        catch { }
                    }
                    cur = cur.BaseType;
                }
            }
            catch { }
        }

        private static bool ShouldTraverseAssembly(
            Assembly asm,
            Assembly? entryAsm,
            Assembly selfAsm,
            Dictionary<Assembly, bool> cache)
        {
            if (ReferenceEquals(asm, selfAsm))
                return false;

            if (cache.TryGetValue(asm, out bool cached))
                return cached;

            bool allowed = entryAsm != null && ReferenceEquals(asm, entryAsm);
            if (!allowed)
            {
                string asmName = asm.GetName().Name ?? string.Empty;
                allowed =
                    asmName.StartsWith("FanControl", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("OpenHardwareMonitor", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("SimpleInjector", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Autofac", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("DryIoc", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("CommunityToolkit", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("GalaSoft", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Prism", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("ReactiveUI", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("System.Reactive", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Microsoft.Extensions.Hosting", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("Microsoft.Win32.SystemEvents", StringComparison.OrdinalIgnoreCase) ||
                    asmName.StartsWith("System.ServiceProcess", StringComparison.OrdinalIgnoreCase);
            }

            cache[asm] = allowed;
            return allowed;
        }

        private static bool IsRuntimeBridgeType(string typeFullName, out bool isTaskBridge)
        {
            isTaskBridge = false;
            if (typeFullName.StartsWith("System.Threading.Tasks.Task", StringComparison.Ordinal) ||
                typeFullName.IndexOf("DelayPromise", StringComparison.Ordinal) >= 0 ||
                typeFullName.IndexOf("ContinuationTask", StringComparison.Ordinal) >= 0)
            {
                isTaskBridge = true;
                return true;
            }

            return
                typeFullName.StartsWith("System.Lazy", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Timers.Timer", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Threading.Timer", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Threading.PeriodicTimer", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Threading.CancellationTokenSource", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Runtime.CompilerServices.AsyncTaskMethodBuilder", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Runtime.CompilerServices.AsyncVoidMethodBuilder", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Runtime.CompilerServices.AsyncMethodBuilderCore", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.ComponentModel.EventHandlerList", StringComparison.Ordinal) ||
                typeFullName.StartsWith("System.Runtime.Loader.AssemblyLoadContext", StringComparison.Ordinal) ||
                typeFullName.StartsWith("Microsoft.Win32.SystemEvents", StringComparison.Ordinal) ||
                typeFullName.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase) ||
                typeFullName.StartsWith("System.ServiceProcess.", StringComparison.Ordinal);
        }

        /// <summary>
        /// Типовой фильтр для полей Task/Promise без привязки к приватным именам полей рантайма .NET:
        /// исключаем шумные системные типы (ExecutionContext, TaskScheduler, Exception, WaitHandle и т.д.),
        /// пропуская любые state-машины, делегаты, таймеры и объекты приложения независимо от версии .NET.
        /// </summary>
        private static bool IsExcludedTaskBridgeType(Type t)
        {
            if (t == typeof(object))
                return false;

            if (typeof(Exception).IsAssignableFrom(t) ||
                typeof(WaitHandle).IsAssignableFrom(t) ||
                typeof(TaskScheduler).IsAssignableFrom(t) ||
                typeof(SynchronizationContext).IsAssignableFrom(t))
            {
                return true;
            }

            string fn = t.FullName ?? t.Name;
            return
                fn.StartsWith("System.Threading.ExecutionContext", StringComparison.Ordinal) ||
                fn.StartsWith("System.Threading.ManualResetEventSlim", StringComparison.Ordinal) ||
                fn.StartsWith("System.Threading.CancellationToken", StringComparison.Ordinal) ||
                fn.StartsWith("System.Threading.Tasks.TaskExceptionHolder", StringComparison.Ordinal) ||
                fn.StartsWith("System.Security.", StringComparison.Ordinal) ||
                fn.StartsWith("System.Diagnostics.StackTrace", StringComparison.Ordinal);
        }

        private int RunSensorDiscoveryBfs(
            Queue<KeyValuePair<object, string>> queue,
            HashSet<object> visited,
            int maxSteps,
            Stopwatch sw,
            long maxElapsedMs,
            int generation,
            DateTime nowUtc,
            Assembly? entryAsm,
            Assembly selfAsm,
            Dictionary<Assembly, bool> asmCache,
            out bool hitTimeBudget,
            out bool wasTruncated)
        {
            int steps = 0;
            hitTimeBudget = false;
            wasTruncated = false;
            while (queue.Count > 0 && steps < maxSteps)
            {
                if (_isClosed)
                {
                    wasTruncated = true;
                    return steps;
                }

                if ((steps & 31) == 0 && sw.ElapsedMilliseconds >= maxElapsedMs)
                {
                    hitTimeBudget = true;
                    break;
                }

                var currentPair = queue.Dequeue();
                object obj = currentPair.Key;
                string contextHint = currentPair.Value;

                if (obj == null || !visited.Add(obj))
                    continue;

                if (ReferenceEquals(obj, _pidOutputTempProxy) ||
                    ReferenceEquals(obj, this))
                {
                    continue;
                }

                if (obj is Delegate rootDel)
                {
                    EnqueueDelegateTargets(rootDel, contextHint, queue, visited);
                    continue;
                }

                if (IsSkippableObject(obj))
                    continue;

                Type type = obj.GetType();
                steps++;
                string typeFullName = type.FullName ?? type.Name;

                // Распаковываем WeakReference / WeakReference<T> (CommunityToolkit.Mvvm WeakReferenceMessenger, AssemblyLoadContext)
                if (obj is WeakReference wr)
                {
                    try
                    {
                        object? target = wr.Target;
                        if (target != null && !IsSkippableObject(target) && !visited.Contains(target))
                        {
                            queue.Enqueue(new KeyValuePair<object, string>(target, contextHint));
                        }
                    }
                    catch { }
                    continue;
                }
                if (type.IsGenericType && typeFullName.StartsWith("System.WeakReference`1", StringComparison.Ordinal))
                {
                    try
                    {
                        MethodInfo? tryGet = type.GetMethod("TryGetTarget", BindingFlags.Instance | BindingFlags.Public);
                        if (tryGet != null)
                        {
                            object?[] args = new object?[] { null };
                            if (Equals(tryGet.Invoke(obj, args), true) && args[0] != null)
                            {
                                object target = args[0]!;
                                if (!IsSkippableObject(target) && !visited.Contains(target))
                                {
                                    queue.Enqueue(new KeyValuePair<object, string>(target, contextHint));
                                }
                            }
                        }
                    }
                    catch { }
                    continue;
                }

                // 1. Проверяем, является ли сам объект датчиком температуры
                TryRegisterTempSensorObject(obj, type, typeFullName, contextHint, _sensorRegistry, generation, nowUtc);

                // 2. Если это словарь или коллекция — проверяем элементы (совместимо с .NET 4.8, .NET 8.0 и .NET 10.0)
                if (obj is IDictionary dict)
                {
                    try
                    {
                        foreach (object? valItem in dict.Values)
                        {
                            if (valItem == null) continue;
                            if (valItem is Delegate dVal)
                            {
                                EnqueueDelegateTargets(dVal, contextHint, queue, visited);
                            }
                            else if (!IsSkippableObject(valItem) && !visited.Contains(valItem))
                            {
                                queue.Enqueue(new KeyValuePair<object, string>(valItem, contextHint));
                            }
                        }
                    }
                    catch { }

                    try
                    {
                        foreach (object? keyItem in dict.Keys)
                        {
                            if (keyItem == null) continue;
                            if (keyItem is Delegate dKey)
                            {
                                EnqueueDelegateTargets(dKey, contextHint, queue, visited);
                            }
                            else if (!IsSkippableObject(keyItem) && !visited.Contains(keyItem))
                            {
                                queue.Enqueue(new KeyValuePair<object, string>(keyItem, contextHint));
                            }
                        }
                    }
                    catch { }
                }
                else if (obj is IEnumerable enumerable && !(obj is string))
                {
                    try
                    {
                        foreach (object? item in enumerable)
                        {
                            if (item == null) continue;
                            if (item is Delegate dItem)
                            {
                                EnqueueDelegateTargets(dItem, contextHint, queue, visited);
                                continue;
                            }

                            Type itemType = item.GetType();
                            if (itemType.IsValueType &&
                                (itemType.Name.IndexOf("KeyValuePair", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 itemType.Name.IndexOf("DictionaryEntry", StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                try
                                {
                                    object? kvVal = null;
                                    PropertyInfo? valProp = itemType.GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
                                    if (valProp != null)
                                    {
                                        kvVal = valProp.GetValue(item, null);
                                    }
                                    else
                                    {
                                        FieldInfo? valF = itemType.GetField("value", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                        kvVal = valF?.GetValue(item);
                                    }

                                    if (kvVal is Delegate dKv)
                                    {
                                        EnqueueDelegateTargets(dKv, contextHint, queue, visited);
                                    }
                                    else if (kvVal != null && !IsSkippableObject(kvVal) && !visited.Contains(kvVal))
                                    {
                                        queue.Enqueue(new KeyValuePair<object, string>(kvVal, contextHint));
                                    }
                                }
                                catch { }
                            }
                            else if (!IsSkippableObject(item) && !visited.Contains(item))
                            {
                                queue.Enqueue(new KeyValuePair<object, string>(item, contextHint));
                            }
                        }
                    }
                    catch { }
                }

                // 3. Обходим ТОЛЬКО поля (FieldInfo) доменных объектов, DI-контейнеров и .NET-мостов (НЕ вызывая геттеры свойств!)
                bool isTaskBridge = false;
                bool isAppDomainObj =
                    ShouldTraverseAssembly(type.Assembly, entryAsm, selfAsm, asmCache) ||
                    typeFullName.StartsWith("FanControl", StringComparison.OrdinalIgnoreCase) ||
                    typeFullName.StartsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase) ||
                    typeFullName.StartsWith("OpenHardwareMonitor", StringComparison.OrdinalIgnoreCase);

                bool canTraverseFields = isAppDomainObj || IsRuntimeBridgeType(typeFullName, out isTaskBridge);

                if (canTraverseFields)
                {
                    Type? curType = type;
                    int depth = 0;
                    while (curType != null && curType != typeof(object) && depth < 8)
                    {
                        depth++;
                        FieldInfo[] fields;
                        try
                        {
                            fields = curType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        }
                        catch
                        {
                            break;
                        }

                        foreach (FieldInfo f in fields)
                        {
                            Type ft = f.FieldType;
                            if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string))
                                continue;

                            if (isTaskBridge && !isAppDomainObj && IsExcludedTaskBridgeType(ft))
                                continue;

                            try
                            {
                                object? child = f.GetValue(obj);
                                if (child == null) continue;

                                if (child is Delegate childDel)
                                {
                                    EnqueueDelegateTargets(childDel, f.Name, queue, visited);
                                }
                                else if (isTaskBridge && !isAppDomainObj && IsExcludedTaskBridgeType(child.GetType()))
                                {
                                    continue;
                                }
                                else if (!IsSkippableObject(child) && !visited.Contains(child))
                                {
                                    queue.Enqueue(new KeyValuePair<object, string>(child, f.Name));
                                }
                            }
                            catch { }
                        }
                        curType = curType.BaseType;
                    }
                }
            }
            wasTruncated = hitTimeBudget || queue.Count > 0;
            return steps;
        }

        /// <summary>
        /// Безопасный фоновый двухфазный полевой (Field-Only) сканер памяти (single-flight в ThreadPool)
        /// с адаптивным бюджетом времени и очисткой фантомных/исчезнувших датчиков по поколениям (_discoveryGeneration).
        /// Фаза 1: приоритетный обход живого графа FanControl.App (WPF) и корней Windows Service (TimerQueue, SystemEvents, AppDomain, AssemblyLoadContext, ServiceBase).
        /// Фаза 2: дополнительный обход статических полей сборок FanControl.*, EntryAssembly, LibreHardwareMonitor и DI-контейнеров.
        /// </summary>
        private void DiscoverInternalFanControlSensors(bool forceFullScan)
        {
            lock (_discoveryStateLock)
            {
                if (_isClosed)
                    return;

                try
                {
                    var sw = Stopwatch.StartNew();
                    bool isColdDiscovery = _discoveredSensors.Count == 0 || forceFullScan;
                    long maxScanMs = isColdDiscovery ? 80L : 35L;
                    int phase1StepLimit = isColdDiscovery ? 6000 : 2500;
                    int phase2StepLimit = isColdDiscovery ? 3000 : 1500;
                    DateTime nowUtc = DateTime.UtcNow;
                    int generation = ++_discoveryGeneration;

                var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var primaryQueue = new Queue<KeyValuePair<object, string>>();
                var asmCache = new Dictionary<Assembly, bool>();
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                Assembly selfAsm = typeof(PumpPidPlugin).Assembly;
                Assembly? entryAsm = null;
                try { entryAsm = Assembly.GetEntryAssembly(); } catch { }

                if (_container != null)
                {
                    primaryQueue.Enqueue(new KeyValuePair<object, string>(_container, "container"));
                }

                // В сервисном режиме _logger (IPluginLogger) может ссылаться на логгер/хост FanControl.Service
                if (_logger != null)
                {
                    primaryQueue.Enqueue(new KeyValuePair<object, string>(_logger, "logger"));
                }

                // Фаза 1A: Application.Current (FanControl.App в настольном WPF-режиме)
                foreach (Assembly asm in assemblies)
                {
                    string asmName = asm.GetName().Name ?? string.Empty;
                    if (!asmName.StartsWith("PresentationFramework", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        Type? appType = asm.GetType("System.Windows.Application", false);
                        if (appType != null)
                        {
                            object? appObj = null;
                            try
                            {
                                PropertyInfo? curProp = appType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public);
                                appObj = curProp?.GetValue(null, null);
                            }
                            catch { }

                            if (appObj == null)
                            {
                                try
                                {
                                    FieldInfo? appField = appType.GetField("_appInstance", BindingFlags.Static | BindingFlags.NonPublic);
                                    appObj = appField?.GetValue(null);
                                }
                                catch { }
                            }

                            if (appObj == null)
                            {
                                foreach (FieldInfo sf in appType.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                                {
                                    try
                                    {
                                        object? candidateApp = sf.GetValue(null);
                                        if (candidateApp != null && appType.IsAssignableFrom(candidateApp.GetType()))
                                        {
                                            appObj = candidateApp;
                                            break;
                                        }
                                    }
                                    catch { }
                                }
                            }

                            if (appObj != null)
                            {
                                EnqueueAppInstanceFields(appObj, primaryQueue, visited);
                            }
                        }
                    }
                    catch { }
                }

                // Фаза 1B: Headless Windows Service корни для FanControl.Service (.NET 8/9/10 и .NET Framework 4.8)
                // 1B-1: System.Threading.TimerQueue (активные Timer / System.Timers.Timer / PeriodicTimer / Task.Delay цикла опроса датчиков)
                try
                {
                    Type? tqType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueue", false);
                    EnqueueStaticFieldsOfType(tqType, "timerQueue", primaryQueue, visited);
                }
                catch { }

                // 1B-2: AppDomain.CurrentDomain / AppContext / Console делегаты (ProcessExit, AssemblyResolve, UnhandledException)
                EnqueueDelegateFieldsOfObject(AppDomain.CurrentDomain, "appDomain", primaryQueue, visited);
                EnqueueStaticFieldsOfType(typeof(AppContext), "appContext", primaryQueue, visited);
                EnqueueStaticFieldsOfType(typeof(Console), "console", primaryQueue, visited);

                // 1B-3: Microsoft.Win32.SystemEvents (PowerModeChanged — обработчик сна/пробуждения FanControl),
                //       AssemblyLoadContext (загрузчик плагинов .NET 8) и System.ServiceProcess.ServiceBase
                foreach (Assembly asm in assemblies)
                {
                    string asmName = asm.GetName().Name ?? string.Empty;
                    try
                    {
                        if (asmName.StartsWith("Microsoft.Win32.SystemEvents", StringComparison.OrdinalIgnoreCase) ||
                            asmName.Equals("System", StringComparison.OrdinalIgnoreCase))
                        {
                            Type? sysEventsType = asm.GetType("Microsoft.Win32.SystemEvents", false);
                            EnqueueStaticFieldsOfType(sysEventsType, "systemEvents", primaryQueue, visited);
                        }

                        if (asmName.StartsWith("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase) ||
                            asmName.StartsWith("System.Runtime.Loader", StringComparison.OrdinalIgnoreCase))
                        {
                            Type? alcType = asm.GetType("System.Runtime.Loader.AssemblyLoadContext", false);
                            if (alcType != null)
                            {
                                try
                                {
                                    MethodInfo? getLc = alcType.GetMethod("GetLoadContext", BindingFlags.Static | BindingFlags.Public);
                                    object? myLc = getLc?.Invoke(null, new object[] { selfAsm });
                                    if (myLc != null && !IsSkippableObject(myLc) && !visited.Contains(myLc))
                                    {
                                        primaryQueue.Enqueue(new KeyValuePair<object, string>(myLc, "pluginAlc"));
                                    }
                                }
                                catch { }

                                EnqueueStaticFieldsOfType(alcType, "alc", primaryQueue, visited);
                            }
                        }

                        if (asmName.StartsWith("System.ServiceProcess", StringComparison.OrdinalIgnoreCase))
                        {
                            Type? svcBaseType = asm.GetType("System.ServiceProcess.ServiceBase", false);
                            EnqueueStaticFieldsOfType(svcBaseType, "serviceBase", primaryQueue, visited);
                        }
                    }
                    catch { }
                }

                int initialRootCount = primaryQueue.Count;
                int totalSteps = RunSensorDiscoveryBfs(
                    primaryQueue, visited, phase1StepLimit, sw, maxScanMs, generation, nowUtc,
                    entryAsm, selfAsm, asmCache, out bool hitTimeBudget, out bool phase1Truncated);

                // Считаем, сколько датчиков увидено в текущем поколении на Фазе 1,
                // и есть ли в реестре привязки не из текущего поколения (например, найденные ранее в Фазе 2).
                int seenInPhase1 = 0;
                bool hasUnseenRegistryBindings = false;
                foreach (DiscoveredTempSensor s in _sensorRegistry.Values)
                {
                    if (s.HasBindingInGeneration(generation)) seenInPhase1++;
                    if (s.HasUnseenBinding(generation)) hasUnseenRegistryBindings = true;
                }

                bool ranPhase2 = false;
                bool phase2Truncated = false;

                // Фаза 2: добираем статические поля сборок FanControl.*, EntryAssembly, LibreHardwareMonitor и DI/MVVM-контейнеров,
                // не вызывая произвольные геттеры свойств (backing-поля автосвойств уже входят в BindingFlags.NonPublic).
                if (!hitTimeBudget && (seenInPhase1 < 3 || forceFullScan || hasUnseenRegistryBindings) && sw.ElapsedMilliseconds < maxScanMs)
                {
                    ranPhase2 = true;
                    var staticQueue = new Queue<KeyValuePair<object, string>>();

                    // Инвалидируем кэш статических FieldInfo при изменении набора загруженных сборок
                    if (_cachedAssemblyCount != assemblies.Length)
                    {
                        _cachedFanControlStaticFields = null;
                    }

                    // Кэшируем статические поля целевых сборок, проверяя бюджет времени
                    if (_cachedFanControlStaticFields == null)
                    {
                        var discoveredFields = new List<FieldInfo>();
                        bool cacheAbortedByBudget = false;

                        foreach (Assembly asm in assemblies)
                        {
                            if (sw.ElapsedMilliseconds >= maxScanMs)
                            {
                                cacheAbortedByBudget = true;
                                break;
                            }

                            if (ReferenceEquals(asm, selfAsm))
                                continue;

                            string asmName = asm.GetName().Name ?? string.Empty;
                            bool isEntry = entryAsm != null && ReferenceEquals(asm, entryAsm);
                            bool isCandidateAsm =
                                isEntry ||
                                asmName.StartsWith("FanControl", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("OpenHardwareMonitor", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("CommunityToolkit", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("SimpleInjector", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("Autofac", StringComparison.OrdinalIgnoreCase) ||
                                asmName.StartsWith("DryIoc", StringComparison.OrdinalIgnoreCase);

                            if (!isCandidateAsm)
                                continue;

                            try
                            {
                                Type[] types;
                                try
                                {
                                    types = asm.GetTypes();
                                }
                                catch (ReflectionTypeLoadException rtle)
                                {
                                    types = rtle.Types.Where(t => t != null).ToArray()!;
                                }

                                for (int ti = 0; ti < types.Length; ti++)
                                {
                                    if ((ti & 31) == 0 && sw.ElapsedMilliseconds >= maxScanMs)
                                    {
                                        cacheAbortedByBudget = true;
                                        break;
                                    }

                                    Type t = types[ti];
                                    if (t == null || t.IsGenericTypeDefinition ||
                                        t.Name.IndexOf("PrivateImplementationDetails", StringComparison.Ordinal) >= 0)
                                        continue;

                                    foreach (FieldInfo sf in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                                    {
                                        Type ft = sf.FieldType;
                                        if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string))
                                            continue;

                                        discoveredFields.Add(sf);
                                    }
                                }

                                if (cacheAbortedByBudget)
                                    break;
                            }
                            catch { }
                        }

                        if (cacheAbortedByBudget)
                        {
                            hitTimeBudget = true;
                            phase2Truncated = true;
                        }
                        else
                        {
                            _cachedFanControlStaticFields = discoveredFields;
                            _cachedAssemblyCount = assemblies.Length;
                        }
                    }

                    if (!hitTimeBudget && _cachedFanControlStaticFields != null)
                    {
                        for (int fi = 0; fi < _cachedFanControlStaticFields.Count; fi++)
                        {
                            if ((fi & 31) == 0 && sw.ElapsedMilliseconds >= maxScanMs)
                            {
                                hitTimeBudget = true;
                                phase2Truncated = true;
                                break;
                            }

                            FieldInfo sf = _cachedFanControlStaticFields[fi];
                            try
                            {
                                object? val = sf.GetValue(null);
                                if (val == null) continue;
                                if (val is Delegate del)
                                {
                                    EnqueueDelegateTargets(del, sf.Name, staticQueue, visited);
                                }
                                else if (!IsSkippableObject(val) && !visited.Contains(val))
                                {
                                    staticQueue.Enqueue(new KeyValuePair<object, string>(val, sf.Name));
                                }
                            }
                            catch { }
                        }

                        if (!hitTimeBudget)
                        {
                            totalSteps += RunSensorDiscoveryBfs(
                                staticQueue, visited, phase2StepLimit, sw, maxScanMs, generation, nowUtc,
                                entryAsm, selfAsm, asmCache, out bool hitPhase2Budget, out phase2Truncated);
                            if (hitPhase2Budget) hitTimeBudget = true;
                        }
                    }
                }

                // Удаляем фантомные датчики и старые привязки ТОЛЬКО после полного неусечённого обхода (без лимита времени и без усечения по шагам),
                // и при условии, что если в реестре были ненайденные в Фазе 1 привязки, Фаза 2 полностью отработала.
                bool scanCompleteForPrune = !hitTimeBudget && !phase1Truncated && !phase2Truncated && (!hasUnseenRegistryBindings || ranPhase2) && totalSteps > 0;
                if (scanCompleteForPrune)
                {
                    var keysToRemove = new List<string>();
                    foreach (var kv in _sensorRegistry)
                    {
                        if (!kv.Value.PruneStaleBindings(generation, nowUtc, 60.0))
                        {
                            keysToRemove.Add(kv.Key);
                        }
                    }
                    for (int i = 0; i < keysToRemove.Count; i++)
                    {
                        _sensorRegistry.Remove(keysToRemove[i]);
                    }
                }

                sw.Stop();
                if (_isClosed)
                    return;

                var activeList = _sensorRegistry.Values
                    .Where(s => s.ReadValue().HasValue)
                    .OrderByDescending(s => s.IsCustom)
                    .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                _discoveredSensors = activeList;
                _telemetryDirty = true;

                if (activeList.Count > 0)
                {
                    Volatile.Write(ref _consecutiveEmptyScans, 0);

                    if (_lastLoggedDiscoveredCount != activeList.Count)
                    {
                        _lastLoggedDiscoveredCount = activeList.Count;
                        int customCnt = activeList.Count(s => s.IsCustom);
                        int hwCnt = activeList.Count - customCnt;
                        _eventLogger?.LogEvent(
                            PidEventCategory.SettlingTime,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Sensor discovery: {0} temperature sensors ({1} custom, {2} hardware) in {3} steps ({4} ms).",
                                activeList.Count, customCnt, hwCnt, totalSteps, sw.ElapsedMilliseconds));
                    }
                }
                else
                {
                    Interlocked.Increment(ref _consecutiveEmptyScans);

                    if (_lastLoggedDiscoveredCount != 0)
                    {
                        _lastLoggedDiscoveredCount = 0;
                        string fcAsms = string.Join(", ", assemblies
                            .Select(a => a.GetName().Name ?? string.Empty)
                            .Where(n => n.StartsWith("FanControl", StringComparison.OrdinalIgnoreCase) ||
                                        n.StartsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(8));
                        _eventLogger?.LogEvent(
                            PidEventCategory.SettlingTime,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Sensor discovery: 0 temperature sensors found after {0} steps ({1} ms) [Host={2}, Service={3}, Roots={4}, Entry={5}, Asms={6}].",
                                totalSteps,
                                sw.ElapsedMilliseconds,
                                _hostProcessName,
                                _isServiceMode,
                                initialRootCount,
                                entryAsm?.GetName().Name ?? "(null)",
                                string.IsNullOrEmpty(fcAsms) ? "(none)" : fcAsms));
                    }
                }
                }
                catch
                {
                }
            }
        }

        private static PropertyInfo? FindPropertyAnywhere(Type type, string propName)
        {
            Type? cur = type;
            while (cur != null && cur != typeof(object))
            {
                PropertyInfo? p = cur.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (p != null) return p;
                cur = cur.BaseType;
            }
            foreach (Type iface in type.GetInterfaces())
            {
                PropertyInfo? ip = iface.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public);
                if (ip != null) return ip;
            }
            return null;
        }

        private static bool HasNonTempToken(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            return
                text.IndexOf("rpm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("mhz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("ghz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("watt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("volt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("power", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("clock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("load", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("usage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("utilization", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("flow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("l/h", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("l/min", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("pwm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("duty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("speed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("current", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("percent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("fps", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("vram", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("memory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("fan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("pump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("%", StringComparison.Ordinal) >= 0;
        }

        private static bool HasExplicitTempHint(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            return
                text.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("°c", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("celsius", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("thermal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("coolant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("liquid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("tdie", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("tctl", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("hotspot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("core", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("vrm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("mos", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("chipset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("ambient", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("nvme", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("ssd", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("cpu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("gpu", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void TryRegisterTempSensorObject(
            object obj,
            Type type,
            string typeFullName,
            string contextHint,
            Dictionary<string, DiscoveredTempSensor> registry,
            int discoveryGeneration,
            DateTime nowUtc)
        {
            try
            {
                // Немедленно отбрасываем управляющие сенсоры плагинов (IPluginControlSensor)
                if (obj is IPluginControlSensor)
                    return;

                string shortTypeName = type.Name ?? string.Empty;

                // Проверяем интерфейсы объекта: сразу отбрасываем вентиляторные/управляющие/кривые,
                // и фиксируем явную реализацию ITempSensor в FanControl.Domain.
                bool hasTempSensorInterface = false;
                try
                {
                    Type[] ifaces = type.GetInterfaces();
                    for (int ii = 0; ii < ifaces.Length; ii++)
                    {
                        string ifaceName = ifaces[ii].Name;
                        if (ifaceName.IndexOf("IFanSensor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            ifaceName.IndexOf("IControlSensor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            ifaceName.IndexOf("IFanCurve", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return;
                        }
                        if (ifaceName.IndexOf("ITempSensor", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hasTempSensorInterface = true;
                        }
                    }
                }
                catch { }

                // Не трогаем ViewModel, UI-классы, кривые и нетемпературные датчики (RPM/Power/Voltage/Flow/Load)
                bool typeHasTemp = shortTypeName.IndexOf("Temp", StringComparison.OrdinalIgnoreCase) >= 0;
                if (shortTypeName.IndexOf("ViewModel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Window", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Service", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Manager", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Factory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("SensorFan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("FanSensor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("FanSpeed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("FanCurve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Graph", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Linear", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Trigger", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Flat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Sync", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    shortTypeName.IndexOf("Command", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (!typeHasTemp && HasNonTempToken(shortTypeName)))
                {
                    return;
                }

                PropertyInfo? valProp = FindPropertyAnywhere(type, "Value");
                PropertyInfo? nameProp = FindPropertyAnywhere(type, "Name");
                if (valProp == null || nameProp == null)
                    return;

                Type valType = valProp.PropertyType;
                if (valType != typeof(float?) && valType != typeof(float) && valType != typeof(double) && valType != typeof(double?))
                    return;

                // Исключаем кривые управления вентиляторами
                if (FindPropertyAnywhere(type, "MinSpeed") != null ||
                    FindPropertyAnywhere(type, "MaxSpeed") != null ||
                    FindPropertyAnywhere(type, "FanSensors") != null)
                {
                    return;
                }

                bool isTemperature = false;
                bool isCustomSensor = false;
                bool hasHardwareSensorType = false;
                string typeAsmName = type.Assembly.GetName().Name ?? string.Empty;
                bool isCoreFanControlType =
                    typeFullName.StartsWith("FanControl.Domain.", StringComparison.OrdinalIgnoreCase) ||
                    typeFullName.StartsWith("FanControl.Service.", StringComparison.OrdinalIgnoreCase) ||
                    typeFullName.StartsWith("FanControl.Application.", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(typeAsmName, "FanControl", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(typeAsmName, "FanControl.Domain", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(typeAsmName, "FanControl.Service", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(typeAsmName, "FanControl.Plugins", StringComparison.OrdinalIgnoreCase);

                PropertyInfo? sensorTypeProp = FindPropertyAnywhere(type, "SensorType");
                if (sensorTypeProp != null)
                {
                    string st = Convert.ToString(sensorTypeProp.GetValue(obj, null), CultureInfo.InvariantCulture) ?? string.Empty;
                    if (string.Equals(st, "Temperature", StringComparison.OrdinalIgnoreCase))
                    {
                        isTemperature = true;
                        isCustomSensor = false;
                        hasHardwareSensorType = true;
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    // Если объект пришёл из нетемпературного поля/коллекции (FanSensors, ControlSensors, PowerSensors и т.п.) — пропускаем
                    bool contextHasTemp = contextHint.IndexOf("Temp", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hasTempSensorInterface && !contextHasTemp &&
                        (contextHint.IndexOf("Fan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         contextHint.IndexOf("Control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         contextHint.IndexOf("Curve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         HasNonTempToken(contextHint)))
                    {
                        return;
                    }

                    bool looksLikeNativeCustom =
                        hasTempSensorInterface ||
                        (isCoreFanControlType &&
                         (typeHasTemp ||
                          shortTypeName.IndexOf("Sensor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("Mix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("TimeAverage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("Average", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("Offset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("Custom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shortTypeName.IndexOf("File", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          contextHasTemp ||
                          contextHint.IndexOf("Custom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          contextHint.IndexOf("Mix", StringComparison.OrdinalIgnoreCase) >= 0));

                    bool looksLikeThirdPartyTempPlugin =
                        !looksLikeNativeCustom &&
                        obj is IPluginSensor &&
                        (contextHasTemp || typeHasTemp || shortTypeName.IndexOf("Thermal", StringComparison.OrdinalIgnoreCase) >= 0);

                    if (!looksLikeNativeCustom && !looksLikeThirdPartyTempPlugin)
                        return;

                    isTemperature = true;
                    isCustomSensor = true;
                }

                if (!isTemperature)
                    return;

                string? name = Convert.ToString(nameProp.GetValue(obj, null), CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(name) ||
                    name!.IndexOf("Pump PID", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("PID:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Distance to TjMax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("TjMax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Resolution", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Thermal Margin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Critical", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Limit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Threshold", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;
                }

                PropertyInfo? idProp =
                    FindPropertyAnywhere(type, "Id") ??
                    FindPropertyAnywhere(type, "Identifier");

                string id = idProp != null
                    ? (Convert.ToString(idProp.GetValue(obj, null), CultureInfo.InvariantCulture) ?? string.Empty)
                    : name;

                if (string.IsNullOrWhiteSpace(id))
                    id = name;

                if (id.IndexOf("/fan/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/control/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/load/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/clock/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/voltage/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/power/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/data/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/factor/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("/throughput/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("pump_pid_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("tjmax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf("distance", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;
                }

                // Для датчиков без явного SensorType и не из ядра FanControl дополнительно проверяем,
                // что имя/ID не относятся к RPM/Voltage/Power/Flow/Load и имеют температурный признак (или пришли из TempSensors).
                if (!hasHardwareSensorType && !hasTempSensorInterface && !isCoreFanControlType)
                {
                    bool contextHasTemp = contextHint.IndexOf("Temp", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool nameOrIdExplicitlyTemp =
                        name.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("°c", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("celsius", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("thermal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        id.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        id.IndexOf("thermal", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (!nameOrIdExplicitlyTemp && (HasNonTempToken(name) || HasNonTempToken(id)))
                        return;
                    if (!contextHasTemp && !HasExplicitTempHint(name) && !HasExplicitTempHint(id))
                        return;
                }

                if (id.StartsWith("/", StringComparison.Ordinal) ||
                    id.StartsWith("NVApi", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("ADL", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("lhm", StringComparison.OrdinalIgnoreCase) ||
                    typeFullName.StartsWith("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase))
                {
                    isCustomSensor = false;
                }

                // Канонизация пути датчика LibreHardwareMonitor (объединение /lpc/nct6687d/temperature/0 и /lpc/nct6687d/0/temperature/0 в один датчик с несколькими живыми источниками)
                string canonicalId = Regex.Replace(id.Trim(), @"/0(/temperature/)", "$1", RegexOptions.IgnoreCase);
                string dedupKey = $"{name.Trim()}|{canonicalId}";

                // Если объект уже есть в реестре — обновляем LastSeenGeneration ДО валидации значения,
                // чтобы единичный транзиентный null/NaN/выброс при скане не вызвал ложное удаление привязки в PruneStaleBindings.
                if (registry.TryGetValue(dedupKey, out DiscoveredTempSensor? existing) &&
                    existing.TouchBindingGeneration(obj, valProp, hasHardwareSensorType, discoveryGeneration))
                {
                    return;
                }

                // Для нового кандидата проверяем, что объект возвращает валидное числовое значение температуры
                var probeBinding = new SensorSourceBinding
                {
                    Target = obj,
                    ValueProp = valProp,
                    HasHardwareSensorType = hasHardwareSensorType
                };
                float? currentVal = probeBinding.PollValue(nowUtc);
                if (!currentVal.HasValue)
                    return;

                if (existing == null)
                {
                    existing = new DiscoveredTempSensor
                    {
                        DedupKey = dedupKey,
                        Id = id,
                        Name = name,
                        IsCustom = isCustomSensor
                    };
                    registry[dedupKey] = existing;
                }

                existing.AddOrUpdateBinding(obj, valProp, hasHardwareSensorType, id, isCustomSensor, discoveryGeneration, nowUtc);
            }
            catch
            {
            }
        }

        private void WriteLiveTelemetryStatus(float actualTemp, string activeSensorLabel, float outputPercent, PumpPidConfig cfg, List<DiscoveredTempSensor> sensorsSnapshot)
        {
            if (string.IsNullOrEmpty(_statusFilePath))
                return;

            try
            {
                long utcMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine($"  \"UpdatedAt\": \"{DateTime.Now:HH:mm:ss.fff}\",");
                sb.AppendLine($"  \"UpdatedAtUnixMs\": {utcMs.ToString(CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"HostProcess\": \"{PumpPidConfigManager.EscapeString(_hostProcessName)}\",");
                sb.AppendLine($"  \"IsServiceMode\": {(_isServiceMode ? "true" : "false")},");
                sb.AppendLine($"  \"IsSensorLost\": {(_isSensorLost ? "true" : "false")},");
                sb.AppendLine($"  \"ActiveSensor\": \"{PumpPidConfigManager.EscapeString(activeSensorLabel)}\",");
                sb.AppendLine($"  \"ActualTempCelsius\": {actualTemp.ToString("F2", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"SetpointCelsius\": {cfg.SetpointCelsius.ToString("F2", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"OutputPercent\": {outputPercent.ToString("F1", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"MinOutputPercent\": {cfg.MinOutputPercent.ToString("F1", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"MaxOutputPercent\": {cfg.MaxOutputPercent.ToString("F1", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"PTerm\": {_pid.CurrentP.ToString("F2", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"ITerm\": {_pid.CurrentI.ToString("F2", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"DTerm\": {_pid.CurrentD.ToString("F2", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"  \"IsAutoMode\": {(cfg.IsAutoMode ? "true" : "false")},");
                sb.AppendLine("  \"Sensors\": [");

                var validSensors = sensorsSnapshot
                    .Select(s => new { s.Id, s.Name, s.IsCustom, Val = s.ReadValue() })
                    .Where(x => x.Val.HasValue)
                    .ToList();

                for (int i = 0; i < validSensors.Count; i++)
                {
                    var s = validSensors[i];
                    string comma = (i < validSensors.Count - 1) ? "," : "";
                    sb.AppendLine($"    {{ \"Id\": \"{PumpPidConfigManager.EscapeString(s.Id)}\", \"Name\": \"{PumpPidConfigManager.EscapeString(s.Name)}\", \"Value\": {s.Val!.Value.ToString("F1", CultureInfo.InvariantCulture)}, \"Custom\": {(s.IsCustom ? "true" : "false")} }}{comma}");
                }

                sb.AppendLine("  ]");
                sb.AppendLine("}");

                PumpPidConfigManager.WriteFileAtomically(_statusFilePath, sb.ToString());
            }
            catch
            {
            }
        }

        public void Close()
        {
            try
            {
                CloseCore();
            }
            catch
            {
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CloseCore()
        {
            _isClosed = true;
            _discoveredSensors = new List<DiscoveredTempSensor>();
            _eventLogger?.LogEvent(PidEventCategory.SettlingTime, "Plugin unloaded (Close).");
            _configManager?.Dispose();
            _configManager = null;
            lock (_discoveryStateLock)
            {
                _cachedFanControlStaticFields = null;
                _cachedAssemblyCount = -1;
                _sensorRegistry.Clear();
            }
            _container = null;
        }
    }
}