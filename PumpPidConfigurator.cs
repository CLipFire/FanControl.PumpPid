using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FanControl.PumpPid.Configurator
{
    public sealed class SensorChoiceItem
    {
        public static bool IsEnglishUi;

        public string Id { get; set; }
        public string Name { get; set; }
        public float Value { get; set; }
        public bool IsCustom { get; set; }

        public override string ToString()
        {
            string tag = IsCustom
                ? (IsEnglishUi ? "★ [Custom] " : "★ [Пользовательский] ")
                : (IsEnglishUi ? "[System] " : "[Системный] ");
            if (string.IsNullOrEmpty(Name)) return tag + (Id ?? "");
            if (string.Equals(Name, Id, StringComparison.OrdinalIgnoreCase))
            {
                return string.Format(CultureInfo.InvariantCulture, "{0}{1}  [{2:F1} °C]", tag, Name, Value);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0}{1}  [{2:F1} °C]  ({3})", tag, Name, Value, Id);
        }
    }

    public sealed class TelemetryPoint
    {
        public double TimeSec { get; set; }
        public float ActualTemp { get; set; }
        public float SetpointTemp { get; set; }
        public float OutputPercent { get; set; }
        public float IntegralPercent { get; set; }
        public float MinLimit { get; set; }
        public float MaxLimit { get; set; }
    }

    /// <summary>
    /// Двухканальный аппаратный осциллограф GDI+ с двойной буферизацией (DoubleBuffered),
    /// вертикальной сеткой секунд (5с / 10с), поддержкой RU/EN локализации и интерактивным
    /// выделением интервала мышью [t1..t2] для расчета Δt (с), ΔT (°C), °C/с, ΔU (%) и %/с.
    /// </summary>
    public sealed class PidOscilloscopeControl : Control
    {
        private readonly List<TelemetryPoint> _points = new List<TelemetryPoint>();
        private int _gridStepSeconds = 5;
        private bool _isEnglish;
        private bool _isDragging;
        private int _dragStartIndex = -1;
        private int _dragEndIndex = -1;

        public event Action<string> OnMeasurementChanged;

        public int GridStepSeconds
        {
            get { return _gridStepSeconds; }
            set
            {
                _gridStepSeconds = (value <= 5) ? 5 : 10;
                Invalidate();
            }
        }

        public bool IsEnglish
        {
            get { return _isEnglish; }
            set
            {
                _isEnglish = value;
                UpdateMeasurementText();
                Invalidate();
            }
        }

        public bool HasSelection
        {
            get { return _dragStartIndex >= 0 && _dragEndIndex >= 0 && _dragStartIndex != _dragEndIndex; }
        }

        public PidOscilloscopeControl()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(9, 14, 26);
            Cursor = Cursors.Cross;
        }

        public string GetDefaultMeasureHint()
        {
            return _isEnglish
                ? "Hold Left Mouse Button on chart and drag horizontally to measure Δt (s) and rate (°C/s, %/s)"
                : "Зажмите левую кнопку мыши на графике и протяните по горизонтали для замера времени Δt (с) и скорости (°C/с, %/с)";
        }

        public void AddSample(TelemetryPoint pt)
        {
            _points.Add(pt);
            if (_points.Count > 90)
            {
                _points.RemoveAt(0);
                if (_dragStartIndex > 0) _dragStartIndex--;
                if (_dragEndIndex > 0) _dragEndIndex--;
            }
            Invalidate();
        }

        public void ClearHistory()
        {
            _points.Clear();
            ClearSelection();
            Invalidate();
        }

        public void ClearSelection()
        {
            _isDragging = false;
            _dragStartIndex = -1;
            _dragEndIndex = -1;
            if (OnMeasurementChanged != null)
            {
                OnMeasurementChanged(GetDefaultMeasureHint());
            }
            Invalidate();
        }

        private Rectangle GetPlotArea()
        {
            int left = 52;
            int right = Math.Max(left + 100, Width - 18);
            int top = 26;
            int bottom = Math.Max(top + 120, Height - 26);
            return new Rectangle(left, top, right - left, bottom - top);
        }

        private int XToSampleIndex(int mouseX)
        {
            if (_points.Count < 2) return -1;
            Rectangle area = GetPlotArea();
            float ratio = (float)(mouseX - area.Left) / Math.Max(1f, (float)area.Width);
            if (ratio < 0f) ratio = 0f;
            if (ratio > 1f) ratio = 1f;
            int idx = (int)Math.Round(ratio * (_points.Count - 1));
            if (idx < 0) idx = 0;
            if (idx >= _points.Count) idx = _points.Count - 1;
            return idx;
        }

        private float IndexToX(int idx, Rectangle area)
        {
            if (_points.Count <= 1) return area.Left;
            return area.Left + ((float)idx / (_points.Count - 1)) * area.Width;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && _points.Count >= 2)
            {
                _isDragging = true;
                _dragStartIndex = XToSampleIndex(e.X);
                _dragEndIndex = _dragStartIndex;
                UpdateMeasurementText();
                Invalidate();
            }
            else if (e.Button == MouseButtons.Right)
            {
                ClearSelection();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_isDragging && _points.Count >= 2)
            {
                _dragEndIndex = XToSampleIndex(e.X);
                UpdateMeasurementText();
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_isDragging)
            {
                _isDragging = false;
                UpdateMeasurementText();
                Invalidate();
            }
        }

        public void UpdateMeasurementText()
        {
            if (OnMeasurementChanged == null) return;
            if (!HasSelection || _points.Count < 2)
            {
                OnMeasurementChanged(GetDefaultMeasureHint());
                return;
            }

            int i1 = Math.Min(_dragStartIndex, _dragEndIndex);
            int i2 = Math.Max(_dragStartIndex, _dragEndIndex);
            if (i1 < 0 || i2 >= _points.Count || i1 == i2) return;

            TelemetryPoint p1 = _points[i1];
            TelemetryPoint p2 = _points[i2];

            double dt = Math.Max(0.1, p2.TimeSec - p1.TimeSec);
            float dT = p2.ActualTemp - p1.ActualTemp;
            double rateT = dT / dt;
            float dU = p2.OutputPercent - p1.OutputPercent;
            double rateU = dU / dt;

            string fmt = _isEnglish
                ? "INTERVAL: Δt = {0:F1} s  |  ΔT = {1:+0.00;-0.00;0.00}°C ({2:F1}->{3:F1}°C, rate {4:+0.000;-0.000;0.000} °C/s)  |  ΔU = {5:+0.0;-0.0;0.0}% ({6:F1}->{7:F1}%, rate {8:+0.00;-0.00;0.00} %/s)"
                : "ЗАМЕР ИНТЕРВАЛА: Δt = {0:F1} с  |  ΔT = {1:+0.00;-0.00;0.00}°C ({2:F1}->{3:F1}°C, скор. {4:+0.000;-0.000;0.000} °C/с)  |  ΔU = {5:+0.0;-0.0;0.0}% ({6:F1}->{7:F1}%, скор. {8:+0.00;-0.00;0.00} %/с)";

            string msg = string.Format(
                CultureInfo.InvariantCulture,
                fmt,
                dt, dT, p1.ActualTemp, p2.ActualTemp, rateT, dU, p1.OutputPercent, p2.OutputPercent, rateU);
            OnMeasurementChanged(msg);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            Rectangle totalArea = GetPlotArea();
            int gap = 22;
            int paneHeight = (totalArea.Height - gap) / 2;
            Rectangle topPane = new Rectangle(totalArea.Left, totalArea.Top, totalArea.Width, paneHeight);
            Rectangle botPane = new Rectangle(totalArea.Left, totalArea.Top + paneHeight + gap, totalArea.Width, paneHeight);

            using (Pen borderPen = new Pen(Color.FromArgb(30, 41, 59), 1f))
            {
                g.DrawRectangle(borderPen, topPane);
                g.DrawRectangle(borderPen, botPane);
            }

            using (Font headerFont = new Font("Segoe UI", 8f, FontStyle.Bold))
            using (Brush skyBrush = new SolidBrush(Color.FromArgb(56, 189, 248)))
            using (Brush emeraldBrush = new SolidBrush(Color.FromArgb(52, 211, 153)))
            {
                string ch1 = _isEnglish
                    ? "CHANNEL 1: SENSOR TEMPERATURE (°C) — cyan  |  SETPOINT (°C) — yellow dashed"
                    : "КАНАЛ 1: ТЕМПЕРАТУРА ДАТЧИКА (°C) — голубая  |  УСТАВКА (°C) — желтый пунктир";
                string ch2 = _isEnglish
                    ? "CHANNEL 2: PUMP CONTROL OUTPUT (%) — green  |  LIMITS [MIN..MAX] — rose dashed"
                    : "КАНАЛ 2: УПРАВЛЯЮЩИЙ СИГНАЛ ПОМПЫ (%) — зеленая  |  ЛИМИТЫ [MIN..MAX] — розовый пунктир";

                g.DrawString(ch1, headerFont, skyBrush, topPane.Left, topPane.Top - 17);
                g.DrawString(ch2, headerFont, emeraldBrush, botPane.Left, botPane.Top - 17);
            }

            if (_points.Count < 2)
            {
                using (Font waitFont = new Font("Segoe UI", 9.5f, FontStyle.Regular))
                using (Brush grayBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
                {
                    string waitMsg = _isEnglish
                        ? "Collecting live telemetry samples from FanControl (waiting 2+ seconds)..."
                        : "Накопление точек телеметрии из FanControl (ожидание 2+ секунд)...";
                    g.DrawString(waitMsg, waitFont, grayBrush, topPane.Left + 20, topPane.Top + topPane.Height / 2 - 10);
                }
                return;
            }

            float minTemp = 1000f;
            float maxTemp = -1000f;
            for (int i = 0; i < _points.Count; i++)
            {
                TelemetryPoint pt = _points[i];
                if (pt.ActualTemp < minTemp) minTemp = pt.ActualTemp;
                if (pt.ActualTemp > maxTemp) maxTemp = pt.ActualTemp;
                if (pt.SetpointTemp < minTemp) minTemp = pt.SetpointTemp;
                if (pt.SetpointTemp > maxTemp) maxTemp = pt.SetpointTemp;
            }
            float pad = Math.Max(2.5f, (maxTemp - minTemp) * 0.25f);
            minTemp = (float)Math.Floor(minTemp - pad);
            maxTemp = (float)Math.Ceiling(maxTemp + pad);
            if (maxTemp - minTemp < 5f) maxTemp = minTemp + 5f;

            // 1. ВЕРТИКАЛЬНАЯ СЕТКА СЕКУНД
            string secUnit = _isEnglish ? "s" : "с";
            using (Pen vGridPen = new Pen(Color.FromArgb(26, 38, 58), 1f))
            using (Font axisFont = new Font("Consolas", 7.5f, FontStyle.Regular))
            using (Brush axisBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            {
                vGridPen.DashStyle = DashStyle.Dot;
                for (int idx = 0; idx < _points.Count; idx++)
                {
                    int secInt = (int)Math.Round(_points[idx].TimeSec);
                    if (secInt % _gridStepSeconds == 0)
                    {
                        float x = IndexToX(idx, totalArea);
                        g.DrawLine(vGridPen, x, topPane.Top, x, topPane.Bottom);
                        g.DrawLine(vGridPen, x, botPane.Top, x, botPane.Bottom);
                        g.DrawString(secInt.ToString(CultureInfo.InvariantCulture) + secUnit, axisFont, axisBrush, x - 12, botPane.Bottom + 4);
                    }
                }

                for (int k = 0; k <= 4; k++)
                {
                    float frac = (float)k / 4f;
                    float y = topPane.Bottom - frac * topPane.Height;
                    float valT = minTemp + frac * (maxTemp - minTemp);
                    g.DrawLine(vGridPen, topPane.Left, y, topPane.Right, y);
                    g.DrawString(string.Format(CultureInfo.InvariantCulture, "{0:F1}°", valT), axisFont, axisBrush, 4, y - 6);
                }

                for (int k = 0; k <= 4; k++)
                {
                    float frac = (float)k / 4f;
                    float y = botPane.Bottom - frac * botPane.Height;
                    float valU = frac * 100f;
                    g.DrawLine(vGridPen, botPane.Left, y, botPane.Right, y);
                    g.DrawString(string.Format(CultureInfo.InvariantCulture, "{0:F0}%", valU), axisFont, axisBrush, 8, y - 6);
                }
            }

            // 2. ЛИНИИ ЛИМИТОВ MIN / MAX НА НИЖНЕМ ГРАФИКЕ
            TelemetryPoint latest = _points[_points.Count - 1];
            float yMinLim = botPane.Bottom - (BumplessClamp(latest.MinLimit, 0f, 100f) / 100f) * botPane.Height;
            float yMaxLim = botPane.Bottom - (BumplessClamp(latest.MaxLimit, 0f, 100f) / 100f) * botPane.Height;

            using (Brush clampZoneBrush = new SolidBrush(Color.FromArgb(22, 244, 63, 94)))
            using (Pen limitPen = new Pen(Color.FromArgb(180, 251, 113, 133), 1.2f))
            {
                limitPen.DashStyle = DashStyle.Dash;
                if (yMaxLim > botPane.Top)
                {
                    g.FillRectangle(clampZoneBrush, botPane.Left, botPane.Top, botPane.Width, yMaxLim - botPane.Top);
                }
                if (botPane.Bottom > yMinLim)
                {
                    g.FillRectangle(clampZoneBrush, botPane.Left, yMinLim, botPane.Width, botPane.Bottom - yMinLim);
                }
                g.DrawLine(limitPen, botPane.Left, yMaxLim, botPane.Right, yMaxLim);
                g.DrawLine(limitPen, botPane.Left, yMinLim, botPane.Right, yMinLim);
            }

            // 3. КРИВЫЕ ТЕМПЕРАТУРЫ, УСТАВКИ И ВЫХОДА ПОМПЫ
            PointF[] tempPts = new PointF[_points.Count];
            PointF[] spPts = new PointF[_points.Count];
            PointF[] outPts = new PointF[_points.Count];
            PointF[] iPts = new PointF[_points.Count];

            for (int i = 0; i < _points.Count; i++)
            {
                TelemetryPoint pt = _points[i];
                float x = IndexToX(i, totalArea);

                float normT = (pt.ActualTemp - minTemp) / Math.Max(0.1f, maxTemp - minTemp);
                float normSp = (pt.SetpointTemp - minTemp) / Math.Max(0.1f, maxTemp - minTemp);
                tempPts[i] = new PointF(x, topPane.Bottom - BumplessClamp(normT, 0f, 1f) * topPane.Height);
                spPts[i] = new PointF(x, topPane.Bottom - BumplessClamp(normSp, 0f, 1f) * topPane.Height);

                float normOut = BumplessClamp(pt.OutputPercent, 0f, 100f) / 100f;
                float normI = BumplessClamp(pt.IntegralPercent, 0f, 100f) / 100f;
                outPts[i] = new PointF(x, botPane.Bottom - normOut * botPane.Height);
                iPts[i] = new PointF(x, botPane.Bottom - normI * botPane.Height);
            }

            using (Pen spPen = new Pen(Color.FromArgb(251, 191, 36), 1.6f))
            using (Pen tempPen = new Pen(Color.FromArgb(56, 189, 248), 2.2f))
            using (Pen iPen = new Pen(Color.FromArgb(150, 167, 139, 250), 1.3f))
            using (Pen outPen = new Pen(Color.FromArgb(52, 211, 153), 2.2f))
            {
                spPen.DashStyle = DashStyle.Dash;
                iPen.DashStyle = DashStyle.Dot;

                g.DrawLines(spPen, spPts);
                g.DrawLines(tempPen, tempPts);
                g.DrawLines(iPen, iPts);
                g.DrawLines(outPen, outPts);
            }

            // 4. ВЫДЕЛЕННЫЙ МЫШЬЮ ИНТЕРВАЛ ЗАМЕРА [t1 .. t2]
            if (HasSelection)
            {
                int i1 = Math.Min(_dragStartIndex, _dragEndIndex);
                int i2 = Math.Max(_dragStartIndex, _dragEndIndex);
                float x1 = IndexToX(i1, totalArea);
                float x2 = IndexToX(i2, totalArea);
                float selW = Math.Max(2f, x2 - x1);

                using (Brush selFill = new SolidBrush(Color.FromArgb(40, 56, 189, 248)))
                using (Pen selLine = new Pen(Color.FromArgb(220, 56, 189, 248), 1.5f))
                {
                    selLine.DashStyle = DashStyle.DashDot;
                    g.FillRectangle(selFill, x1, topPane.Top, selW, topPane.Height);
                    g.FillRectangle(selFill, x1, botPane.Top, selW, botPane.Height);

                    g.DrawLine(selLine, x1, topPane.Top, x1, botPane.Bottom);
                    g.DrawLine(selLine, x2, topPane.Top, x2, botPane.Bottom);
                }

                using (Brush dotBrush = new SolidBrush(Color.FromArgb(251, 191, 36)))
                {
                    g.FillEllipse(dotBrush, tempPts[i1].X - 4, tempPts[i1].Y - 4, 8, 8);
                    g.FillEllipse(dotBrush, tempPts[i2].X - 4, tempPts[i2].Y - 4, 8, 8);
                    g.FillEllipse(dotBrush, outPts[i1].X - 4, outPts[i1].Y - 4, 8, 8);
                    g.FillEllipse(dotBrush, outPts[i2].X - 4, outPts[i2].Y - 4, 8, 8);
                }
            }
        }

        private static float BumplessClamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    public sealed class MainForm : Form
    {
        private string _pluginsDir;
        private string _configPath;
        private string _statusPath;
        private string _logPath;
        private PumpPidEventLogger _eventLogger;

        private bool _isEnglish;
        private Button _btnLangRu;
        private Button _btnLangEn;

        private Label _lblSec1Title;
        private Label _lblSensorSub;
        private Button _btnRefreshSensors;
        private Label _lblSensorFilter;

        private Label _lblSec2Title;
        private Label _lblSetpointTitle;
        private Label _lblMinOutTitle;
        private Label _lblMaxOutTitle;
        private Label _lblSafeOutTitle;

        private Label _lblSec3Title;
        private Label _lblKpTitle;
        private Label _lblKiTitle;
        private Label _lblKdTitle;
        private Label _lblTauTitle;
        private Label _lblBandTitle;

        private Button _btnApply;
        private Label _lblTelHeader;
        private Label _lblConnStatus;
        private Label _lblOscHeader;
        private Button _btnClearSel;

        private Label _lblLiveTemp;
        private Label _lblLiveOutput;
        private Label _lblLiveSensorName;
        private Label _lblLivePidTerms;
        private Panel _barOutputFill;
        private Panel _barOutputTrack;

        private ComboBox _cmbSensors;
        private TextBox _txtCustomSensor;
        private NumericUpDown _numSetpoint;
        private TrackBar _trkSetpoint;

        private NumericUpDown _numMinOut;
        private NumericUpDown _numMaxOut;
        private NumericUpDown _numSafeOut;

        private NumericUpDown _numKp;
        private NumericUpDown _numKi;
        private NumericUpDown _numKd;
        private NumericUpDown _numTau;
        private NumericUpDown _numSettlingBand;

        private RadioButton _rbAuto;
        private RadioButton _rbManual;
        private NumericUpDown _numManualOut;
        private CheckBox _chkFileLogging;

        private PidOscilloscopeControl _oscilloscope;
        private Label _lblMeasureBanner;
        private Button _btnPauseChart;
        private Button _btnGridStep;
        private bool _chartPaused;
        private string _lastStatusTimestamp = string.Empty;
        private long _firstSampleUnixMs;
        private long _lastSampleUnixMs;
        private double _sampleCounterSec;
        private float _lastOutPct;
        private string _lastActiveSensor = string.Empty;
        private string _lastUpdatedAt = string.Empty;
        private string _lastHostProcess = string.Empty;
        private bool _lastIsServiceMode;
        private bool _isTelemetryFresh;
        private string _lastSavedTimeStr = string.Empty;
        private DateTime _lastComboRefreshUtc = DateTime.MinValue;
        private long _lastLogFileLength = -1;
        private DateTime _lastLogWriteUtc = DateTime.MinValue;

        private TextBox _txtLog;
        private Label _lblSaveStatus;
        private Timer _pollTimer;
        private bool _suppressEvents;
        private bool _hasLoadedConfig;
        private bool _forceNextComboRefresh;
        private int _lastSensorCount = -1;

        public MainForm(string pluginsDir)
        {
            SetPluginsDirectory(pluginsDir);

            Text = "Настройка PID-регулятора помпы и Осциллограф — FanControl";
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(1240, 770);
            MinimumSize = new Size(1160, 720);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(15, 23, 42);
            ForeColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9f, FontStyle.Regular);

            BuildUi();
            LoadConfigIntoUi();
            ApplyLanguage(_isEnglish, false);
            PollLiveStatus();

            _pollTimer = new Timer();
            _pollTimer.Interval = 650;
            _pollTimer.Tick += delegate { PollLiveStatus(); };
            _pollTimer.Start();
        }

        private void BuildUi()
        {
            int leftW = 500;
            int rightX = 524;
            int rightW = 684;

            // =========================================================================
            // ЛЕВАЯ КОЛОНКА: НАСТРОЙКИ ДАТЧИКА, УСТАВКИ, ДИАПАЗОНА MIN..MAX И КОЭФФИЦИЕНТОВ
            // =========================================================================
            int yLeft = 14;

            // 1. ВЫБОР ДАТЧИКА ТЕМПЕРАТУРЫ
            Panel pnlSensor = CreateCardPanel(14, yLeft, leftW, 128);
            _lblSec1Title = CreateLabel("1. ВЫБОР ДАТЧИКА ТЕМПЕРАТУРЫ (ИСТОЧНИК)", 12, 10, 460, 18,
                new Font("Segoe UI", 9f, FontStyle.Bold), Color.FromArgb(56, 189, 248));
            pnlSensor.Controls.Add(_lblSec1Title);

            _lblSensorSub = CreateLabel("Датчики, обнаруженные в запущенном FanControl:", 12, 32, 340, 18,
                Font, Color.FromArgb(203, 213, 225));
            pnlSensor.Controls.Add(_lblSensorSub);

            _btnRefreshSensors = new Button();
            _btnRefreshSensors.Text = "Обновить список";
            _btnRefreshSensors.Location = new Point(358, 28);
            _btnRefreshSensors.Size = new Size(128, 24);
            _btnRefreshSensors.FlatStyle = FlatStyle.Flat;
            _btnRefreshSensors.BackColor = Color.FromArgb(51, 65, 85);
            _btnRefreshSensors.ForeColor = Color.White;
            _btnRefreshSensors.Click += delegate
            {
                try
                {
                    if (File.Exists(_configPath))
                    {
                        File.SetLastWriteTimeUtc(_configPath, DateTime.UtcNow);
                    }
                }
                catch
                {
                }
                _lastSensorCount = -1;
                _forceNextComboRefresh = true;
                PollLiveStatus();
            };
            pnlSensor.Controls.Add(_btnRefreshSensors);
            _btnRefreshSensors.BringToFront();

            _cmbSensors = new ComboBox();
            _cmbSensors.Location = new Point(12, 58);
            _cmbSensors.Size = new Size(474, 26);
            _cmbSensors.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbSensors.BackColor = Color.FromArgb(15, 23, 42);
            _cmbSensors.ForeColor = Color.White;
            _cmbSensors.SelectedIndexChanged += OnSensorComboSelected;
            pnlSensor.Controls.Add(_cmbSensors);

            _lblSensorFilter = CreateLabel("Фильтр / ID датчика:", 12, 94, 130, 18,
                new Font("Segoe UI", 8.5f), Color.FromArgb(148, 163, 184));
            pnlSensor.Controls.Add(_lblSensorFilter);

            _txtCustomSensor = new TextBox();
            _txtCustomSensor.Location = new Point(144, 92);
            _txtCustomSensor.Size = new Size(342, 22);
            _txtCustomSensor.BackColor = Color.FromArgb(15, 23, 42);
            _txtCustomSensor.ForeColor = Color.FromArgb(125, 211, 252);
            _txtCustomSensor.BorderStyle = BorderStyle.FixedSingle;
            pnlSensor.Controls.Add(_txtCustomSensor);

            Controls.Add(pnlSensor);
            yLeft += 138;

            // 2. УСТАВКА ТЕМПЕРАТУРЫ (°C) И ДИАПАЗОН ОБОРОТОВ ПОМПЫ (MIN % .. MAX % / SAFE %)
            Panel pnlRange = CreateCardPanel(14, yLeft, leftW, 152);
            _lblSec2Title = CreateLabel("2. УСТАВКА (°C) И ДИАПАЗОН ПОМПЫ (MIN % — MAX % / SAFE %)", 12, 10, 476, 18,
                new Font("Segoe UI", 9f, FontStyle.Bold), Color.FromArgb(56, 189, 248));
            pnlRange.Controls.Add(_lblSec2Title);

            _lblSetpointTitle = CreateLabel("Целевая уставка (°C):", 12, 40, 150, 20, Font, Color.White);
            pnlRange.Controls.Add(_lblSetpointTitle);

            _numSetpoint = CreateNumeric(166, 37, 74, 15m, 95m, 0.5m, 1);
            _numSetpoint.ValueChanged += delegate
            {
                if (_suppressEvents) return;
                int trkVal = Math.Max(15, Math.Min(95, (int)Math.Round(_numSetpoint.Value)));
                _trkSetpoint.Value = trkVal;
                SaveConfigFromUi();
            };
            pnlRange.Controls.Add(_numSetpoint);

            _trkSetpoint = new TrackBar();
            _trkSetpoint.Location = new Point(246, 33);
            _trkSetpoint.Size = new Size(240, 34);
            _trkSetpoint.Minimum = 15;
            _trkSetpoint.Maximum = 95;
            _trkSetpoint.TickFrequency = 5;
            _trkSetpoint.ValueChanged += delegate
            {
                if (_suppressEvents) return;
                _suppressEvents = true;
                _numSetpoint.Value = _trkSetpoint.Value;
                _suppressEvents = false;
                SaveConfigFromUi();
            };
            pnlRange.Controls.Add(_trkSetpoint);

            _lblMinOutTitle = CreateLabel("Мин. обороты (Min %):", 12, 81, 155, 20, Font, Color.FromArgb(251, 191, 36));
            pnlRange.Controls.Add(_lblMinOutTitle);

            _numMinOut = CreateNumeric(168, 78, 72, 0m, 100m, 1m, 0);
            _numMinOut.ValueChanged += delegate
            {
                if (_suppressEvents) return;
                if (_numMinOut.Value > _numMaxOut.Value) _numMaxOut.Value = _numMinOut.Value;
                SaveConfigFromUi();
            };
            pnlRange.Controls.Add(_numMinOut);

            _lblMaxOutTitle = CreateLabel("Макс. обороты (Max %):", 252, 81, 160, 20, Font, Color.FromArgb(52, 211, 153));
            pnlRange.Controls.Add(_lblMaxOutTitle);

            _numMaxOut = CreateNumeric(414, 78, 72, 0m, 100m, 1m, 0);
            _numMaxOut.ValueChanged += delegate
            {
                if (_suppressEvents) return;
                if (_numMaxOut.Value < _numMinOut.Value) _numMinOut.Value = _numMaxOut.Value;
                SaveConfigFromUi();
            };
            pnlRange.Controls.Add(_numMaxOut);

            _lblSafeOutTitle = CreateLabel("Безопасный выход при потере датчика (Safe %):", 12, 117, 395, 20, Font, Color.FromArgb(248, 113, 113));
            pnlRange.Controls.Add(_lblSafeOutTitle);

            _numSafeOut = CreateNumeric(414, 114, 72, 0m, 100m, 1m, 1);
            _numSafeOut.Value = 50m;
            _numSafeOut.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlRange.Controls.Add(_numSafeOut);

            Controls.Add(pnlRange);
            yLeft += 162;

            // 3. КОЭФФИЦИЕНТЫ PID И РЕЖИМ АВТО / РУЧНОЙ
            Panel pnlPid = CreateCardPanel(14, yLeft, leftW, 192);
            _lblSec3Title = CreateLabel("3. КОЭФФИЦИЕНТЫ PID И РЕЖИМ (БЕЗУДАРНЫЙ ПЕРЕХОД)", 12, 10, 470, 18,
                new Font("Segoe UI", 9f, FontStyle.Bold), Color.FromArgb(56, 189, 248));
            pnlPid.Controls.Add(_lblSec3Title);

            _lblKpTitle = CreateLabel("Kp (Проп.):", 12, 40, 75, 20, Font, Color.White);
            pnlPid.Controls.Add(_lblKpTitle);
            _numKp = CreateNumeric(90, 37, 68, 0.05m, 50m, 0.05m, 2);
            _numKp.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numKp);

            _lblKiTitle = CreateLabel("Ki (Инт.):", 172, 40, 68, 20, Font, Color.White);
            pnlPid.Controls.Add(_lblKiTitle);
            _numKi = CreateNumeric(242, 37, 68, 0.0m, 20m, 0.05m, 2);
            _numKi.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numKi);

            _lblKdTitle = CreateLabel("Kd (Диф.):", 324, 40, 72, 20, Font, Color.White);
            pnlPid.Controls.Add(_lblKdTitle);
            _numKd = CreateNumeric(400, 37, 86, 0.0m, 30m, 0.1m, 2);
            _numKd.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numKd);

            _lblTauTitle = CreateLabel("Фильтр дифференциала Tau (сек):", 12, 76, 225, 20, Font, Color.FromArgb(203, 213, 225));
            pnlPid.Controls.Add(_lblTauTitle);
            _numTau = CreateNumeric(242, 73, 68, 0.1m, 20m, 0.2m, 1);
            _numTau.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numTau);

            _lblBandTitle = CreateLabel("Допуск ±°C:", 320, 76, 86, 20, Font, Color.FromArgb(203, 213, 225));
            pnlPid.Controls.Add(_lblBandTitle);
            _numSettlingBand = CreateNumeric(410, 73, 76, 0.1m, 5.0m, 0.1m, 2);
            _numSettlingBand.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numSettlingBand);

            _rbAuto = new RadioButton();
            _rbAuto.Text = "АВТО (PID-регулятор)";
            _rbAuto.Location = new Point(12, 112);
            _rbAuto.Size = new Size(190, 24);
            _rbAuto.ForeColor = Color.FromArgb(52, 211, 153);
            _rbAuto.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _rbAuto.CheckedChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_rbAuto);

            _rbManual = new RadioButton();
            _rbManual.Text = "РУЧНОЙ РЕЖИМ (%):";
            _rbManual.Location = new Point(210, 112);
            _rbManual.Size = new Size(180, 24);
            _rbManual.ForeColor = Color.FromArgb(251, 191, 36);
            _rbManual.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            pnlPid.Controls.Add(_rbManual);

            _numManualOut = CreateNumeric(400, 111, 86, 0m, 100m, 1m, 1);
            _numManualOut.ValueChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_numManualOut);

            _chkFileLogging = new CheckBox();
            _chkFileLogging.Text = "Запись лога событий в файл (PumpPidEvents.log)";
            _chkFileLogging.Location = new Point(12, 150);
            _chkFileLogging.Size = new Size(460, 22);
            _chkFileLogging.ForeColor = Color.FromArgb(203, 213, 225);
            _chkFileLogging.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _chkFileLogging.Checked = true;
            _chkFileLogging.CheckedChanged += delegate { if (!_suppressEvents) SaveConfigFromUi(); };
            pnlPid.Controls.Add(_chkFileLogging);

            Controls.Add(pnlPid);
            yLeft += 202;

            // Кнопка применения + Журнал событий слева внизу
            _btnApply = new Button();
            _btnApply.Text = "ПРИМЕНИТЬ НАСТРОЙКИ К FANCONTROL (МГНОВЕННО)";
            _btnApply.Location = new Point(14, yLeft);
            _btnApply.Size = new Size(leftW, 34);
            _btnApply.FlatStyle = FlatStyle.Flat;
            _btnApply.BackColor = Color.FromArgb(2, 132, 199);
            _btnApply.ForeColor = Color.White;
            _btnApply.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _btnApply.Click += delegate { SaveConfigFromUi(); };
            Controls.Add(_btnApply);
            yLeft += 38;

            _lblSaveStatus = CreateLabel("Готово к работе. Все изменения сохраняются автоматически.", 14, yLeft, leftW, 18,
                new Font("Segoe UI", 8.2f), Color.FromArgb(52, 211, 153));
            Controls.Add(_lblSaveStatus);
            yLeft += 22;

            _txtLog = new TextBox();
            _txtLog.Location = new Point(14, yLeft);
            _txtLog.Size = new Size(leftW, 136);
            _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.FromArgb(9, 14, 26);
            _txtLog.ForeColor = Color.FromArgb(148, 163, 184);
            _txtLog.Font = new Font("Consolas", 8.2f);
            _txtLog.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(_txtLog);

            // =========================================================================
            // ПРАВАЯ КОЛОНКА: ТЕЛЕМЕТРИЯ + ПЕРЕКЛЮЧАТЕЛЬ ЯЗЫКА (RU/EN) + ОСЦИЛЛОГРАФ
            // =========================================================================
            int yRight = 14;

            Panel pnlTelemetry = CreateCardPanel(rightX, yRight, rightW, 108);
            pnlTelemetry.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblTelHeader = CreateLabel("ТЕЛЕМЕТРИЯ FANCONTROL", 14, 8, 250, 18,
                new Font("Segoe UI", 8.5f, FontStyle.Bold), Color.FromArgb(56, 189, 248));
            pnlTelemetry.Controls.Add(_lblTelHeader);

            _lblConnStatus = CreateLabel("○ Ожидание FanControl...", 270, 8, 252, 18,
                new Font("Segoe UI", 8.2f, FontStyle.Bold), Color.FromArgb(251, 191, 36));
            pnlTelemetry.Controls.Add(_lblConnStatus);

            // Переключатель языка RU | EN в правом верхнем углу карточки телеметрии
            Label lblLangTag = CreateLabel("Lang:", 530, 8, 42, 18,
                new Font("Segoe UI", 8.2f, FontStyle.Bold), Color.FromArgb(148, 163, 184));
            lblLangTag.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            pnlTelemetry.Controls.Add(lblLangTag);

            _btnLangRu = new Button();
            _btnLangRu.Text = "RU";
            _btnLangRu.Location = new Point(574, 5);
            _btnLangRu.Size = new Size(44, 22);
            _btnLangRu.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnLangRu.FlatStyle = FlatStyle.Flat;
            _btnLangRu.Font = new Font("Segoe UI", 8f, FontStyle.Bold);
            _btnLangRu.Click += delegate { ApplyLanguage(false, true); };
            pnlTelemetry.Controls.Add(_btnLangRu);
            _btnLangRu.BringToFront();

            _btnLangEn = new Button();
            _btnLangEn.Text = "EN";
            _btnLangEn.Location = new Point(622, 5);
            _btnLangEn.Size = new Size(44, 22);
            _btnLangEn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnLangEn.FlatStyle = FlatStyle.Flat;
            _btnLangEn.Font = new Font("Segoe UI", 8f, FontStyle.Bold);
            _btnLangEn.Click += delegate { ApplyLanguage(true, true); };
            pnlTelemetry.Controls.Add(_btnLangEn);
            _btnLangEn.BringToFront();

            _lblLiveTemp = CreateLabel("--.- °C", 14, 28, 170, 34,
                new Font("Segoe UI", 19f, FontStyle.Bold), Color.FromArgb(251, 191, 36));
            pnlTelemetry.Controls.Add(_lblLiveTemp);

            _lblLiveOutput = CreateLabel("Помпа: --.- %", 190, 28, 250, 34,
                new Font("Segoe UI", 18f, FontStyle.Bold), Color.FromArgb(52, 211, 153));
            pnlTelemetry.Controls.Add(_lblLiveOutput);

            _lblLiveSensorName = CreateLabel("Активный датчик: ожидание данных от FanControl...", 14, 64, 650, 18,
                new Font("Segoe UI", 8.5f, FontStyle.Regular), Color.FromArgb(148, 163, 184));
            pnlTelemetry.Controls.Add(_lblLiveSensorName);

            _lblLivePidTerms = CreateLabel("PID: P = 0.0% | I = 0.0% | D = 0.0%", 14, 84, 420, 18,
                new Font("Consolas", 8.8f, FontStyle.Regular), Color.FromArgb(203, 213, 225));
            pnlTelemetry.Controls.Add(_lblLivePidTerms);

            _barOutputTrack = new Panel();
            _barOutputTrack.Location = new Point(440, 86);
            _barOutputTrack.Size = new Size(226, 12);
            _barOutputTrack.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _barOutputTrack.BackColor = Color.FromArgb(51, 65, 85);
            _barOutputFill = new Panel();
            _barOutputFill.Location = new Point(0, 0);
            _barOutputFill.Size = new Size(80, 12);
            _barOutputFill.BackColor = Color.FromArgb(16, 185, 129);
            _barOutputTrack.Controls.Add(_barOutputFill);
            pnlTelemetry.Controls.Add(_barOutputTrack);

            Controls.Add(pnlTelemetry);
            yRight += 118;

            // Панель управления осциллографом и плашка замера интервала мышью
            Panel pnlChartCard = CreateCardPanel(rightX, yRight, rightW, 580);
            pnlChartCard.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            _lblOscHeader = CreateLabel("ОСЦИЛЛОГРАФ ПЕРЕХОДНЫХ ПРОЦЕССОВ", 14, 9, 315, 20,
                new Font("Segoe UI", 9f, FontStyle.Bold), Color.FromArgb(56, 189, 248));
            pnlChartCard.Controls.Add(_lblOscHeader);

            _btnGridStep = new Button();
            _btnGridStep.Text = "Сетка: 5 сек";
            _btnGridStep.Location = new Point(344, 6);
            _btnGridStep.Size = new Size(104, 24);
            _btnGridStep.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnGridStep.FlatStyle = FlatStyle.Flat;
            _btnGridStep.BackColor = Color.FromArgb(51, 65, 85);
            _btnGridStep.ForeColor = Color.White;
            _btnGridStep.Click += delegate
            {
                int next = (_oscilloscope.GridStepSeconds == 5) ? 10 : 5;
                _oscilloscope.GridStepSeconds = next;
                UpdateGridStepButtonText();
            };
            pnlChartCard.Controls.Add(_btnGridStep);
            _btnGridStep.BringToFront();

            _btnPauseChart = new Button();
            _btnPauseChart.Text = "Пауза графика";
            _btnPauseChart.Location = new Point(454, 6);
            _btnPauseChart.Size = new Size(110, 24);
            _btnPauseChart.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnPauseChart.FlatStyle = FlatStyle.Flat;
            _btnPauseChart.BackColor = Color.FromArgb(51, 65, 85);
            _btnPauseChart.ForeColor = Color.White;
            _btnPauseChart.Click += delegate
            {
                _chartPaused = !_chartPaused;
                UpdatePauseButtonText();
                _btnPauseChart.BackColor = _chartPaused ? Color.FromArgb(180, 83, 9) : Color.FromArgb(51, 65, 85);
            };
            pnlChartCard.Controls.Add(_btnPauseChart);
            _btnPauseChart.BringToFront();

            _btnClearSel = new Button();
            _btnClearSel.Text = "Сброс замера";
            _btnClearSel.Location = new Point(570, 6);
            _btnClearSel.Size = new Size(100, 24);
            _btnClearSel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnClearSel.FlatStyle = FlatStyle.Flat;
            _btnClearSel.BackColor = Color.FromArgb(51, 65, 85);
            _btnClearSel.ForeColor = Color.White;
            _btnClearSel.Click += delegate { _oscilloscope.ClearSelection(); };
            pnlChartCard.Controls.Add(_btnClearSel);
            _btnClearSel.BringToFront();

            _lblMeasureBanner = CreateLabel(
                "Зажмите левую кнопку мыши на графике и протяните по горизонтали для замера времени Δt (с) и скорости (°C/с, %/с)",
                14, 34, 656, 20,
                new Font("Consolas", 8.5f, FontStyle.Bold), Color.FromArgb(125, 211, 252));
            _lblMeasureBanner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            pnlChartCard.Controls.Add(_lblMeasureBanner);

            _oscilloscope = new PidOscilloscopeControl();
            _oscilloscope.Location = new Point(12, 58);
            _oscilloscope.Size = new Size(660, 508);
            _oscilloscope.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _oscilloscope.OnMeasurementChanged += delegate(string text)
            {
                _lblMeasureBanner.Text = text;
            };
            pnlChartCard.Controls.Add(_oscilloscope);

            Controls.Add(pnlChartCard);
        }

        private void UpdateGridStepButtonText()
        {
            int step = (_oscilloscope != null) ? _oscilloscope.GridStepSeconds : 5;
            _btnGridStep.Text = _isEnglish
                ? ("Grid: " + step.ToString(CultureInfo.InvariantCulture) + " sec")
                : ("Сетка: " + step.ToString(CultureInfo.InvariantCulture) + " сек");
        }

        private void UpdatePauseButtonText()
        {
            if (_isEnglish)
            {
                _btnPauseChart.Text = _chartPaused ? "Resume Chart" : "Pause Chart";
            }
            else
            {
                _btnPauseChart.Text = _chartPaused ? "Пуск графика" : "Пауза графика";
            }
        }

        private void ApplyLanguage(bool isEnglish, bool saveToConfig)
        {
            _isEnglish = isEnglish;
            SensorChoiceItem.IsEnglishUi = isEnglish;

            _btnLangRu.BackColor = !isEnglish ? Color.FromArgb(2, 132, 199) : Color.FromArgb(51, 65, 85);
            _btnLangRu.ForeColor = Color.White;
            _btnLangEn.BackColor = isEnglish ? Color.FromArgb(2, 132, 199) : Color.FromArgb(51, 65, 85);
            _btnLangEn.ForeColor = Color.White;

            if (isEnglish)
            {
                Text = "Pump PID Controller & Oscilloscope Configurator — FanControl";
                _lblSec1Title.Text = "1. TEMPERATURE SENSOR SELECTION (SOURCE)";
                _lblSensorSub.Text = "Sensors discovered in running FanControl:";
                _btnRefreshSensors.Text = "Refresh List";
                _lblSensorFilter.Text = "Sensor ID / Filter:";

                _lblSec2Title.Text = "2. SETPOINT (°C) & PUMP RANGE (MIN % — MAX % / SAFE %)";
                _lblSetpointTitle.Text = "Target Setpoint (°C):";
                _lblMinOutTitle.Text = "Min Pump Speed (%):";
                _lblMaxOutTitle.Text = "Max Pump Speed (%):";
                _lblSafeOutTitle.Text = "Safe Output on Sensor Loss (Safe %):";

                _lblSec3Title.Text = "3. PID GAINS & MODE (BUMPLESS TRANSFER)";
                _lblKpTitle.Text = "Kp (Prop.):";
                _lblKiTitle.Text = "Ki (Int.):";
                _lblKdTitle.Text = "Kd (Deriv.):";
                _lblTauTitle.Text = "Derivative Filter Tau (sec):";
                _lblBandTitle.Text = "Band ±°C:";
                _rbAuto.Text = "AUTO (PID Controller)";
                _rbManual.Text = "MANUAL MODE (%):";
                _chkFileLogging.Text = "Log events to file (PumpPidEvents.log)";

                _btnApply.Text = "APPLY SETTINGS TO FANCONTROL (INSTANT HOT-RELOAD)";
                _lblTelHeader.Text = "FANCONTROL LIVE TELEMETRY";
                _lblOscHeader.Text = "TRANSIENT OSCILLOSCOPE";
                _btnClearSel.Text = "Reset Measure";
            }
            else
            {
                Text = "Настройка PID-регулятора помпы и Осциллограф — FanControl";
                _lblSec1Title.Text = "1. ВЫБОР ДАТЧИКА ТЕМПЕРАТУРЫ (ИСТОЧНИК)";
                _lblSensorSub.Text = "Датчики, обнаруженные в запущенном FanControl:";
                _btnRefreshSensors.Text = "Обновить список";
                _lblSensorFilter.Text = "Фильтр / ID датчика:";

                _lblSec2Title.Text = "2. УСТАВКА (°C) И ДИАПАЗОН ПОМПЫ (MIN % — MAX % / SAFE %)";
                _lblSetpointTitle.Text = "Целевая уставка (°C):";
                _lblMinOutTitle.Text = "Мин. обороты (Min %):";
                _lblMaxOutTitle.Text = "Макс. обороты (Max %):";
                _lblSafeOutTitle.Text = "Безопасный выход при потере датчика (Safe %):";

                _lblSec3Title.Text = "3. КОЭФФИЦИЕНТЫ PID И РЕЖИМ (БЕЗУДАРНЫЙ ПЕРЕХОД)";
                _lblKpTitle.Text = "Kp (Проп.):";
                _lblKiTitle.Text = "Ki (Инт.):";
                _lblKdTitle.Text = "Kd (Диф.):";
                _lblTauTitle.Text = "Фильтр дифференциала Tau (сек):";
                _lblBandTitle.Text = "Допуск ±°C:";
                _rbAuto.Text = "АВТО (PID-регулятор)";
                _rbManual.Text = "РУЧНОЙ РЕЖИМ (%):";
                _chkFileLogging.Text = "Запись лога событий в файл (PumpPidEvents.log)";

                _btnApply.Text = "ПРИМЕНИТЬ НАСТРОЙКИ К FANCONTROL (МГНОВЕННО)";
                _lblTelHeader.Text = "ТЕЛЕМЕТРИЯ FANCONTROL";
                _lblOscHeader.Text = "ОСЦИЛЛОГРАФ ПЕРЕХОДНЫХ ПРОЦЕССОВ";
                _btnClearSel.Text = "Сброс замера";
            }

            UpdateSaveStatusText();
            UpdateGridStepButtonText();
            UpdatePauseButtonText();

            if (_oscilloscope != null)
            {
                _oscilloscope.IsEnglish = isEnglish;
            }

            // Refresh ComboBox items text so [Пользовательский] <-> [Custom] updates immediately
            if (_cmbSensors != null && _cmbSensors.Items.Count > 0)
            {
                _suppressEvents = true;
                int sel = _cmbSensors.SelectedIndex;
                object[] copy = new object[_cmbSensors.Items.Count];
                _cmbSensors.Items.CopyTo(copy, 0);
                _cmbSensors.Items.Clear();
                _cmbSensors.Items.AddRange(copy);
                _cmbSensors.SelectedIndex = sel;
                _suppressEvents = false;
            }

            UpdateLiveTelemetryLabels();

            if (saveToConfig && !_suppressEvents)
            {
                SaveConfigFromUi();
            }
        }

        private void UpdateSaveStatusText()
        {
            if (string.IsNullOrEmpty(_lastSavedTimeStr))
            {
                _lblSaveStatus.Text = _isEnglish
                    ? "Ready. All changes are saved and applied automatically."
                    : "Готово к работе. Все изменения сохраняются автоматически.";
            }
            else
            {
                _lblSaveStatus.Text = _isEnglish
                    ? ("Saved at " + _lastSavedTimeStr + " (applied to FanControl)")
                    : ("Сохранено в " + _lastSavedTimeStr + " (применено к FanControl)");
            }
        }

        private void UpdateLiveTelemetryLabels()
        {
            if (_lblConnStatus != null)
            {
                if (_isTelemetryFresh)
                {
                    string host = string.IsNullOrEmpty(_lastHostProcess)
                        ? (_lastIsServiceMode ? "FanControl.Service" : "FanControl")
                        : _lastHostProcess;
                    _lblConnStatus.ForeColor = Color.FromArgb(52, 211, 153);
                    _lblConnStatus.Text = _isEnglish
                        ? ("● Connected: " + host)
                        : ("● Подключено: " + host);
                }
                else
                {
                    _lblConnStatus.ForeColor = Color.FromArgb(251, 191, 36);
                    _lblConnStatus.Text = _isEnglish
                        ? "○ Waiting for FanControl..."
                        : "○ Ожидание FanControl...";
                }
            }

            if (string.IsNullOrEmpty(_lastUpdatedAt))
            {
                _lblLiveOutput.Text = _isEnglish ? "Pump: --.- %" : "Помпа: --.- %";
                _lblLiveSensorName.Text = _isEnglish
                    ? "Active sensor: waiting for telemetry from FanControl..."
                    : "Активный датчик: ожидание данных от FanControl...";
                return;
            }

            _lblLiveOutput.Text = string.Format(
                CultureInfo.InvariantCulture,
                _isEnglish ? "Pump: {0:F1} %" : "Помпа: {0:F1} %",
                _lastOutPct);

            string displaySensor = _lastActiveSensor ?? "";
            if (_isEnglish)
            {
                displaySensor = displaySensor.Replace("[Пользовательский]", "[Custom]");
                _lblLiveSensorName.Text = "Active sensor: " + displaySensor + "  (updated at " + _lastUpdatedAt + ")";
            }
            else
            {
                _lblLiveSensorName.Text = "Активный датчик: " + displaySensor + "  (обновлено в " + _lastUpdatedAt + ")";
            }
        }

        private void OnSensorComboSelected(object sender, EventArgs e)
        {
            if (_suppressEvents) return;
            SensorChoiceItem item = _cmbSensors.SelectedItem as SensorChoiceItem;
            if (item != null && !string.IsNullOrEmpty(item.Id))
            {
                _txtCustomSensor.Text = item.Id;
                SaveConfigFromUi();
            }
        }

        private void LoadConfigIntoUi()
        {
            try
            {
                _suppressEvents = true;

                PumpPidConfig cfg;
                if (File.Exists(_configPath))
                {
                    string rawJson = ReadSharedTextFile(_configPath);
                    if (string.IsNullOrEmpty(rawJson))
                    {
                        // Не сбрасываем UI в значения по умолчанию при временном сбое чтения файла!
                        return;
                    }
                    cfg = PumpPidConfigManager.ParseJson(rawJson, new PumpPidConfig());
                }
                else
                {
                    cfg = new PumpPidConfig();
                }

                _isEnglish = string.Equals(cfg.UiLanguage ?? "ru", "en", StringComparison.OrdinalIgnoreCase);
                _txtCustomSensor.Text = string.IsNullOrEmpty(cfg.SourceSensorId) ? "Core Average" : cfg.SourceSensorId;

                decimal sp = ClampDec((decimal)cfg.SetpointCelsius, 15m, 95m);
                _numSetpoint.Value = sp;
                _trkSetpoint.Value = (int)Math.Round(sp);

                _numMinOut.Value = ClampDec((decimal)cfg.MinOutputPercent, 0m, 100m);
                _numMaxOut.Value = ClampDec((decimal)cfg.MaxOutputPercent, 0m, 100m);
                _numSafeOut.Value = ClampDec((decimal)cfg.SafeOutputPercent, 0m, 100m);

                _numKp.Value = ClampDec((decimal)cfg.Kp, 0.05m, 50m);
                _numKi.Value = ClampDec((decimal)cfg.Ki, 0m, 20m);
                _numKd.Value = ClampDec((decimal)cfg.Kd, 0m, 30m);
                _numTau.Value = ClampDec((decimal)cfg.DerivativeFilterTau, 0.1m, 20m);
                _numSettlingBand.Value = ClampDec((decimal)cfg.SettlingBandCelsius, 0.1m, 5.0m);

                _rbAuto.Checked = cfg.IsAutoMode;
                _rbManual.Checked = !cfg.IsAutoMode;
                _numManualOut.Value = ClampDec((decimal)cfg.ManualOutputPercent, 0m, 100m);
                _chkFileLogging.Checked = cfg.EnableFileLogging;

                if (_eventLogger != null)
                {
                    _eventLogger.EnableFileLogging = cfg.EnableFileLogging;
                }

                _hasLoadedConfig = true;
            }
            catch
            {
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private void SaveConfigFromUi()
        {
            try
            {
                if (!_hasLoadedConfig && File.Exists(_configPath))
                {
                    LoadConfigIntoUi();
                    if (!_hasLoadedConfig)
                    {
                        _lblSaveStatus.Text = _isEnglish
                            ? "Skipped save: existing PumpPidConfig.json is temporarily busy."
                            : "Сохранение отложено: файл PumpPidConfig.json временно занят.";
                        return;
                    }
                }

                PumpPidConfig nextCfg = new PumpPidConfig
                {
                    UiLanguage = _isEnglish ? "en" : "ru",
                    SourceSensorId = (_txtCustomSensor.Text ?? "Core Average").Trim(),
                    SetpointCelsius = (float)_numSetpoint.Value,
                    Kp = (float)_numKp.Value,
                    Ki = (float)_numKi.Value,
                    Kd = (float)_numKd.Value,
                    DerivativeFilterTau = (float)_numTau.Value,
                    MinOutputPercent = (float)_numMinOut.Value,
                    MaxOutputPercent = (float)_numMaxOut.Value,
                    IsAutoMode = _rbAuto.Checked,
                    ManualOutputPercent = (float)_numManualOut.Value,
                    SafeOutputPercent = (float)_numSafeOut.Value,
                    EnableFileLogging = _chkFileLogging.Checked,
                    SettlingBandCelsius = (float)_numSettlingBand.Value
                };

                PumpPidConfigManager.SaveAndLogChanges(_configPath, nextCfg, _eventLogger);

                _lastSavedTimeStr = DateTime.Now.ToString("HH:mm:ss");
                UpdateSaveStatusText();
            }
            catch (Exception ex)
            {
                _lblSaveStatus.Text = (_isEnglish ? "Error: " : "Ошибка: ") + ex.Message;
            }
        }

        private void SetPluginsDirectory(string pluginsDir)
        {
            _hasLoadedConfig = false;
            _pluginsDir = pluginsDir;
            _configPath = Path.Combine(pluginsDir, "PumpPidConfig.json");
            _statusPath = Path.Combine(pluginsDir, "PumpPidLiveStatus.json");
            _logPath = Path.Combine(pluginsDir, "PumpPidEvents.log");
            _eventLogger = new PumpPidEventLogger(null, _logPath, true);
        }

        private static string ReadSharedTextFile(string filePath)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        string content = sr.ReadToEnd();
                        if (!string.IsNullOrEmpty(content) && content.TrimEnd().EndsWith("}", StringComparison.Ordinal))
                        {
                            return content;
                        }
                    }
                }
                catch
                {
                }
                System.Threading.Thread.Sleep(15);
            }
            return string.Empty;
        }

        private static string UnescapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        private void RefreshComboBoxTemperaturesFromJson(string json, bool forceImmediate)
        {
            if (string.IsNullOrEmpty(json) || _cmbSensors == null) return;
            var matches = Regex.Matches(json, "\\{\\s*\"Id\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"\\s*,\\s*\"Name\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"\\s*,\\s*\"Value\"\\s*:\\s*([-+]?[0-9]*\\.?[0-9]+)(?:\\s*,\\s*\"Custom\"\\s*:\\s*(true|false))?\\s*\\}");
            if (matches.Count == 0) return;

            if (matches.Count != _lastSensorCount || _cmbSensors.Items.Count != matches.Count)
            {
                if (_cmbSensors.DroppedDown) return;

                _lastSensorCount = matches.Count;
                _lastComboRefreshUtc = DateTime.UtcNow;
                _suppressEvents = true;
                string currentCustom = (_txtCustomSensor.Text ?? "").Trim();
                SensorChoiceItem prevSelected = _cmbSensors.SelectedItem as SensorChoiceItem;
                string prevSelectedId = (prevSelected != null) ? prevSelected.Id : string.Empty;
                _cmbSensors.Items.Clear();

                int exactCustomIdx = -1;
                int prevSelectedIdx = -1;
                int partialCustomIdx = -1;

                for (int idx = 0; idx < matches.Count; idx++)
                {
                    Match m = matches[idx];
                    float val = 0f;
                    float.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
                    bool isCust = m.Groups.Count > 4 && string.Equals(m.Groups[4].Value, "true", StringComparison.OrdinalIgnoreCase);
                    var item = new SensorChoiceItem
                    {
                        Id = UnescapeJson(m.Groups[1].Value),
                        Name = UnescapeJson(m.Groups[2].Value),
                        Value = val,
                        IsCustom = isCust
                    };
                    _cmbSensors.Items.Add(item);

                    if (!string.IsNullOrEmpty(currentCustom))
                    {
                        if (exactCustomIdx < 0 &&
                            (string.Equals(item.Id, currentCustom, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(item.Name, currentCustom, StringComparison.OrdinalIgnoreCase)))
                        {
                            exactCustomIdx = idx;
                        }
                        else if (partialCustomIdx < 0 &&
                            (item.Name.IndexOf(currentCustom, StringComparison.OrdinalIgnoreCase) >= 0 ||
                             item.Id.IndexOf(currentCustom, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            partialCustomIdx = idx;
                        }
                    }

                    if (prevSelectedIdx < 0 && !string.IsNullOrEmpty(prevSelectedId) &&
                        string.Equals(item.Id, prevSelectedId, StringComparison.OrdinalIgnoreCase))
                    {
                        prevSelectedIdx = idx;
                    }
                }

                int selectedIdx = (exactCustomIdx >= 0)
                    ? exactCustomIdx
                    : (prevSelectedIdx >= 0 ? prevSelectedIdx : partialCustomIdx);

                if (selectedIdx >= 0) _cmbSensors.SelectedIndex = selectedIdx;
                _suppressEvents = false;
                return;
            }

            if (_cmbSensors.DroppedDown)
            {
                return;
            }

            if (!forceImmediate && (DateTime.UtcNow - _lastComboRefreshUtc).TotalSeconds < 1.0)
            {
                return;
            }

            _lastComboRefreshUtc = DateTime.UtcNow;
            _suppressEvents = true;
            try
            {
                for (int idx = 0; idx < matches.Count; idx++)
                {
                    string id = UnescapeJson(matches[idx].Groups[1].Value);
                    float val = 0f;
                    if (!float.TryParse(matches[idx].Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                        continue;

                    int targetIndex = -1;
                    SensorChoiceItem targetItem = null;
                    if (idx < _cmbSensors.Items.Count)
                    {
                        var candidate = _cmbSensors.Items[idx] as SensorChoiceItem;
                        if (candidate != null && string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase))
                        {
                            targetItem = candidate;
                            targetIndex = idx;
                        }
                    }
                    if (targetItem == null)
                    {
                        for (int k = 0; k < _cmbSensors.Items.Count; k++)
                        {
                            var candidate = _cmbSensors.Items[k] as SensorChoiceItem;
                            if (candidate != null && string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase))
                            {
                                targetItem = candidate;
                                targetIndex = k;
                                break;
                            }
                        }
                    }

                    if (targetItem != null && targetIndex >= 0 && Math.Abs(targetItem.Value - val) >= 0.05f)
                    {
                        targetItem.Value = val;
                        _cmbSensors.Items[targetIndex] = targetItem;
                    }
                }
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private void PollLiveStatus()
        {
            try
            {
                // Если файл статуса отсутствует или не обновлялся более 3.0 секунд — проверяем путь к запущенным процессам FanControl / FanControl.Service
                bool statusMissingOrStale = !File.Exists(_statusPath);
                if (!statusMissingOrStale)
                {
                    try
                    {
                        statusMissingOrStale = (DateTime.UtcNow - File.GetLastWriteTimeUtc(_statusPath)).TotalSeconds > 3.0;
                    }
                    catch
                    {
                        statusMissingOrStale = true;
                    }
                }

                if (statusMissingOrStale)
                {
                    string detected = TryGetRunningFanControlPluginsDir();
                    if (!string.IsNullOrEmpty(detected) &&
                        !string.Equals(detected, _pluginsDir, StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(detected))
                    {
                        SetPluginsDirectory(detected);
                        UnblockDownloadedFilesInFolder(detected);
                        LoadConfigIntoUi();
                        statusMissingOrStale = !File.Exists(_statusPath) ||
                            (DateTime.UtcNow - File.GetLastWriteTimeUtc(_statusPath)).TotalSeconds > 3.0;
                    }
                }

                _isTelemetryFresh = !statusMissingOrStale;

                if (!_hasLoadedConfig && File.Exists(_configPath))
                {
                    LoadConfigIntoUi();
                }

                if (File.Exists(_statusPath))
                {
                    string json = ReadSharedTextFile(_statusPath);
                    if (!string.IsNullOrEmpty(json))
                    {
                        float actualTemp = ReadJsonFloat(json, "ActualTempCelsius", 0f);
                        float setpointTemp = ReadJsonFloat(json, "SetpointCelsius", (float)_numSetpoint.Value);
                        float outPct = ReadJsonFloat(json, "OutputPercent", 0f);
                        float minLim = ReadJsonFloat(json, "MinOutputPercent", (float)_numMinOut.Value);
                        float maxLim = ReadJsonFloat(json, "MaxOutputPercent", (float)_numMaxOut.Value);
                        float p = ReadJsonFloat(json, "PTerm", 0f);
                        float i = ReadJsonFloat(json, "ITerm", 0f);
                        float d = ReadJsonFloat(json, "DTerm", 0f);
                        string activeSensor = ReadJsonString(json, "ActiveSensor", "");
                        string updatedAt = ReadJsonString(json, "UpdatedAt", "");
                        long updatedAtUnixMs = ReadJsonLong(json, "UpdatedAtUnixMs", 0L);
                        string hostProcess = ReadJsonString(json, "HostProcess", "");
                        bool isSvcMode = ReadJsonBool(json, "IsServiceMode", false);

                        _lastOutPct = outPct;
                        _lastActiveSensor = activeSensor;
                        _lastUpdatedAt = updatedAt;
                        _lastHostProcess = hostProcess;
                        _lastIsServiceMode = isSvcMode;

                        _lblLiveTemp.Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} °C", actualTemp);
                        UpdateLiveTelemetryLabels();
                        _lblLivePidTerms.Text = string.Format(CultureInfo.InvariantCulture,
                            "PID: P = {0:+0.0;-0.0;0.0}% | I = {1:F1}% | D = {2:+0.0;-0.0;0.0}%", p, i, d);

                        int w = Math.Max(4, Math.Min(226, (int)Math.Round(outPct / 100f * 226f)));
                        _barOutputFill.Width = w;

                        bool isNewSample = false;
                        double sampleTimeSec = _sampleCounterSec;

                        if (updatedAtUnixMs > 0L)
                        {
                            if (updatedAtUnixMs != _lastSampleUnixMs)
                            {
                                if (_firstSampleUnixMs <= 0L || updatedAtUnixMs < _firstSampleUnixMs)
                                {
                                    _firstSampleUnixMs = updatedAtUnixMs;
                                }
                                _lastSampleUnixMs = updatedAtUnixMs;
                                _lastStatusTimestamp = updatedAt;
                                sampleTimeSec = (updatedAtUnixMs - _firstSampleUnixMs) / 1000.0;
                                _sampleCounterSec = sampleTimeSec;
                                isNewSample = true;
                            }
                        }
                        else if (!string.IsNullOrEmpty(updatedAt) && updatedAt != _lastStatusTimestamp)
                        {
                            _lastStatusTimestamp = updatedAt;
                            _sampleCounterSec += 0.65;
                            sampleTimeSec = _sampleCounterSec;
                            isNewSample = true;
                        }

                        if (!_chartPaused && isNewSample)
                        {
                            _oscilloscope.AddSample(new TelemetryPoint
                            {
                                TimeSec = sampleTimeSec,
                                ActualTemp = actualTemp,
                                SetpointTemp = setpointTemp,
                                OutputPercent = outPct,
                                IntegralPercent = i,
                                MinLimit = minLim,
                                MaxLimit = maxLim
                            });
                        }

                        // Обновляем список найденных датчиков и их живые показания [XX.X °C]
                        RefreshComboBoxTemperaturesFromJson(json, _forceNextComboRefresh);
                        _forceNextComboRefresh = false;
                    }
                }
                else
                {
                    UpdateLiveTelemetryLabels();
                }

                // Читаем только последние 8 КБ лог-файла и только при изменении его размера/времени записи
                if (File.Exists(_logPath))
                {
                    var fi = new FileInfo(_logPath);
                    if (fi.Length != _lastLogFileLength || fi.LastWriteTimeUtc != _lastLogWriteUtc)
                    {
                        _lastLogFileLength = fi.Length;
                        _lastLogWriteUtc = fi.LastWriteTimeUtc;
                        _txtLog.Text = ReadTailLogLines(_logPath, 10, 8192);
                    }
                }
            }
            catch
            {
            }
        }

        private static string ReadTailLogLines(string filePath, int maxLines, int tailBytes)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length == 0) return string.Empty;
                    long startPos = Math.Max(0L, fs.Length - tailBytes);
                    fs.Seek(startPos, SeekOrigin.Begin);
                    int count = (int)(fs.Length - startPos);
                    byte[] buffer = new byte[count];
                    int read = fs.Read(buffer, 0, count);
                    string chunk = Encoding.UTF8.GetString(buffer, 0, read);
                    string[] rawLines = chunk.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    int firstIdx = (startPos > 0 && rawLines.Length > 1) ? 1 : 0;
                    int takeFrom = Math.Max(firstIdx, rawLines.Length - maxLines);
                    var sb = new StringBuilder();
                    for (int k = rawLines.Length - 1; k >= takeFrom; k--)
                    {
                        sb.AppendLine(rawLines[k]);
                    }
                    return sb.ToString();
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static Panel CreateCardPanel(int x, int y, int w, int h)
        {
            var p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = Color.FromArgb(30, 41, 59);
            p.BorderStyle = BorderStyle.FixedSingle;
            return p;
        }

        private static Label CreateLabel(string text, int x, int y, int w, int h, Font font, Color color)
        {
            var l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.Font = font;
            l.ForeColor = color;
            return l;
        }

        private static NumericUpDown CreateNumeric(int x, int y, int w, decimal min, decimal max, decimal inc, int decimals)
        {
            var n = new NumericUpDown();
            n.Location = new Point(x, y);
            n.Size = new Size(w, 24);
            n.Minimum = min;
            n.Maximum = max;
            n.Increment = inc;
            n.DecimalPlaces = decimals;
            n.BackColor = Color.FromArgb(15, 23, 42);
            n.ForeColor = Color.White;
            return n;
        }

        private static decimal ClampDec(decimal val, decimal min, decimal max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static string EscapeJson(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static string ReadJsonString(string json, string key, string def)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : def;
        }

        private static float ReadJsonFloat(string json, string key, float def)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*([-+]?[0-9]*\\.?[0-9]+)", RegexOptions.IgnoreCase);
            float v;
            if (m.Success && float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                return v;
            return def;
        }

        private static long ReadJsonLong(string json, string key, long def)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*([0-9]+)", RegexOptions.IgnoreCase);
            long v;
            if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                return v;
            return def;
        }

        private static bool ReadJsonBool(string json, string key, bool def)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
            bool b;
            if (m.Success && bool.TryParse(m.Groups[1].Value, out b))
                return b;
            return def;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFile(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        private static void UnblockDownloadedFilesInFolder(string folder)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
                foreach (string file in Directory.GetFiles(folder))
                {
                    try
                    {
                        DeleteFile(file + ":Zone.Identifier");
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static void AddPluginsCandidatesFromExePath(string exePath, List<string> candidates)
        {
            if (string.IsNullOrEmpty(exePath)) return;
            try
            {
                string fcDir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(fcDir)) return;

                string directPlugins = Path.Combine(fcDir, "Plugins");
                if (Directory.Exists(directPlugins))
                {
                    AddUniqueDir(candidates, directPlugins);
                }

                DirectoryInfo parent = Directory.GetParent(fcDir);
                if (parent != null)
                {
                    string parentPlugins = Path.Combine(parent.FullName, "Plugins");
                    if (Directory.Exists(parentPlugins))
                    {
                        AddUniqueDir(candidates, parentPlugins);
                    }
                }
            }
            catch
            {
            }
        }

        private static void AddUniqueDir(List<string> list, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            string norm = dir.TrimEnd('\\', '/');
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], norm, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            list.Add(norm);
        }

        private static string ExtractExePathFromCommandLine(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int endQuote = trimmed.IndexOf('\"', 1);
                if (endQuote > 1)
                {
                    return trimmed.Substring(1, endQuote - 1);
                }
            }

            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                return trimmed.Substring(0, exeIdx + 4).Trim('\"');
            }
            return trimmed.Trim('\"');
        }

        private static string PickBestPluginsDir(List<string> candidates, bool requirePluginFiles)
        {
            string bestDir = null;
            DateTime bestStatusUtc = DateTime.MinValue;
            int bestPriority = -1;

            for (int i = 0; i < candidates.Count; i++)
            {
                string dir = candidates[i];
                if (!Directory.Exists(dir)) continue;

                string statusFile = Path.Combine(dir, "PumpPidLiveStatus.json");
                string dllFile = Path.Combine(dir, "FanControl.PumpPid.dll");
                string cfgFile = Path.Combine(dir, "PumpPidConfig.json");

                int priority = 0;
                DateTime statusUtc = DateTime.MinValue;

                if (File.Exists(statusFile))
                {
                    try
                    {
                        statusUtc = File.GetLastWriteTimeUtc(statusFile);
                        double ageSec = (DateTime.UtcNow - statusUtc).TotalSeconds;
                        priority = (ageSec <= 10.0) ? 4 : 3;
                    }
                    catch
                    {
                        priority = 2;
                    }
                }
                else if (File.Exists(dllFile))
                {
                    priority = 2;
                }
                else if (File.Exists(cfgFile))
                {
                    priority = 1;
                }

                if (requirePluginFiles && priority < 1)
                {
                    continue;
                }

                if (priority > bestPriority ||
                    (priority == bestPriority && statusUtc > bestStatusUtc))
                {
                    bestPriority = priority;
                    bestStatusUtc = statusUtc;
                    bestDir = dir;
                }
            }

            return bestDir;
        }

        /// <summary>
        /// Автоматически находит папку FanControlPlugins по запущенным процессам FanControl.Service / FanControl
        /// и по записям служб Windows в реестре (работает даже без прав администратора, когда служба запущена от LocalSystem).
        /// </summary>
        private static string TryGetRunningFanControlPluginsDir()
        {
            var candidates = new List<string>();
            string[] processNames = new[] { "FanControl.Service", "FanControl" };

            for (int pIdx = 0; pIdx < processNames.Length; pIdx++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(processNames[pIdx]);
                    for (int i = 0; i < procs.Length; i++)
                    {
                        string exePath = null;
                        try
                        {
                            if (procs[i].MainModule != null)
                            {
                                exePath = procs[i].MainModule.FileName;
                            }
                        }
                        catch
                        {
                        }

                        if (string.IsNullOrEmpty(exePath))
                        {
                            IntPtr hProc = IntPtr.Zero;
                            try
                            {
                                // PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
                                hProc = OpenProcess(0x1000, false, procs[i].Id);
                                if (hProc != IntPtr.Zero)
                                {
                                    var sb = new StringBuilder(1024);
                                    int cap = sb.Capacity;
                                    if (QueryFullProcessImageName(hProc, 0, sb, ref cap))
                                    {
                                        exePath = sb.ToString();
                                    }
                                }
                            }
                            catch
                            {
                            }
                            finally
                            {
                                if (hProc != IntPtr.Zero) CloseHandle(hProc);
                            }
                        }

                        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                        {
                            AddPluginsCandidatesFromExePath(exePath, candidates);
                        }
                    }
                }
                catch
                {
                }
            }

            // Резервный поиск пути службы FanControl* через реестр Windows (доступно обычному пользователю на чтение)
            try
            {
                using (RegistryKey servicesKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services", false))
                {
                    if (servicesKey != null)
                    {
                        string[] subKeys = servicesKey.GetSubKeyNames();
                        for (int i = 0; i < subKeys.Length; i++)
                        {
                            if (subKeys[i].IndexOf("FanControl", StringComparison.OrdinalIgnoreCase) < 0)
                                continue;

                            try
                            {
                                using (RegistryKey svcKey = servicesKey.OpenSubKey(subKeys[i], false))
                                {
                                    if (svcKey != null)
                                    {
                                        object rawImg = svcKey.GetValue("ImagePath");
                                        if (rawImg != null)
                                        {
                                            string imgPath = ExtractExePathFromCommandLine(Environment.ExpandEnvironmentVariables(rawImg.ToString()));
                                            if (!string.IsNullOrEmpty(imgPath))
                                            {
                                                AddPluginsCandidatesFromExePath(imgPath, candidates);
                                            }
                                        }
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return PickBestPluginsDir(candidates, false);
        }

        private static string ResolveFanControlPluginsFolder(string[] args)
        {
            // 1. Если передан явный путь через аргумент командной строки
            if (args != null && args.Length > 0 && !string.IsNullOrEmpty(args[0]) && Directory.Exists(args[0]))
            {
                return args[0];
            }

            // 2. Автоматический поиск по запущенным процессам FanControl.Service / FanControl и службе Windows
            string runningPluginsDir = TryGetRunningFanControlPluginsDir();
            if (!string.IsNullOrEmpty(runningPluginsDir))
            {
                return runningPluginsDir;
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            var fallbackCandidates = new List<string>();

            // 3. Если сам .exe лежит прямо внутри папки FanControlPlugins (рядом с родительским FanControl.exe или FanControl.Service.exe)
            DirectoryInfo parentDir = Directory.GetParent(baseDir);
            if (parentDir != null &&
                (File.Exists(Path.Combine(parentDir.FullName, "FanControl.exe")) ||
                 File.Exists(Path.Combine(parentDir.FullName, "FanControl.Service.exe"))))
            {
                AddUniqueDir(fallbackCandidates, baseDir);
            }

            // 4. Если .exe лежит в корневой папке FanControl рядом с FanControl.exe / FanControl.Service.exe
            if ((File.Exists(Path.Combine(baseDir, "FanControl.exe")) ||
                 File.Exists(Path.Combine(baseDir, "FanControl.Service.exe"))) &&
                Directory.Exists(Path.Combine(baseDir, "Plugins")))
            {
                AddUniqueDir(fallbackCandidates, Path.Combine(baseDir, "Plugins"));
            }

            // 5. Проверка стандартных путей установки FanControl
            string[] commonDirs = new[]
            {
                @"C:\Program Files\FanControl\Plugins",
                @"C:\Program Files (x86)\FanControl\Plugins",
                @"D:\Program Files\FanControl\Plugins",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FanControl", "Plugins"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl", "Plugins")
            };
            for (int i = 0; i < commonDirs.Length; i++)
            {
                if (Directory.Exists(commonDirs[i]))
                {
                    AddUniqueDir(fallbackCandidates, commonDirs[i]);
                }
            }

            string picked = PickBestPluginsDir(fallbackCandidates, true);
            return !string.IsNullOrEmpty(picked) ? picked : baseDir;
        }

        private static bool IsRunningAsAdministrator()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                if (identity != null)
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Проверяет реальное право записи в каталог Plugins (если установщик уже выдал права Users:Modify,
        /// запрос UAC не требуется и VirtualStore не включается).
        /// </summary>
        private static bool CanWriteToDirectory(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            string probeName = ".pumppid_acl_probe_" + Guid.NewGuid().ToString("N") + ".tmp";
            string probePath = Path.Combine(dir, probeName);
            try
            {
                using (FileStream fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.WriteByte(0x20);
                }

                // Проверяем, не перенаправил ли Windows UAC VirtualStore запись в %LOCALAPPDATA%VirtualStore
                bool redirectedToVirtualStore = false;
                try
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(localAppData) && dir.Length > 3 && dir[1] == ':')
                    {
                        string relDir = dir.Substring(3);
                        string vsProbe = Path.Combine(Path.Combine(localAppData, "VirtualStore"), Path.Combine(relDir, probeName));
                        if (File.Exists(vsProbe))
                        {
                            redirectedToVirtualStore = true;
                            try { File.Delete(vsProbe); } catch { }
                        }
                    }
                }
                catch
                {
                }

                try { File.Delete(probePath); } catch { }
                return !redirectedToVirtualStore;
            }
            catch
            {
                try { if (File.Exists(probePath)) File.Delete(probePath); } catch { }
                return false;
            }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string dir = ResolveFanControlPluginsFolder(args);

            // Запрашиваем UAC-повышение прав ТОЛЬКО если фактическая проверка показала отсутствие прав записи в папку Plugins
            // (если Install-Plugin.ps1 уже выдал права Users:Modify, конфигуратор открывается мгновенно без окна UAC).
            bool alreadyTriedElevate = args != null && args.Length > 1 && string.Equals(args[1], "--no-elevate", StringComparison.OrdinalIgnoreCase);
            if (!alreadyTriedElevate && !IsRunningAsAdministrator() && !CanWriteToDirectory(dir))
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = Application.ExecutablePath,
                        Arguments = "\"" + dir.TrimEnd('\\') + "\" --no-elevate",
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    Process.Start(psi);
                    return;
                }
                catch
                {
                }
            }

            // Автоматически снимаем блокировку Windows (Zone.Identifier) со скачанных из интернета файлов плагина
            UnblockDownloadedFilesInFolder(dir);

            Application.Run(new MainForm(dir));
        }
    }
}