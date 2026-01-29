using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace 采样率验证
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        private SerialPort serialPort;
        private CancellationTokenSource cts;
        private readonly object dataLock = new object();

        // 数据缓冲区 - 存储原始数据和滤波后数据
        private List<DataPoint> rawDataBuffer = new List<DataPoint>(100000);
        private List<DataPoint> breathFilteredBuffer = new List<DataPoint>(100000);  // 呼吸信号
        private List<DataPoint> bloodFilteredBuffer = new List<DataPoint>(100000);   // 血流信号
        private long totalDataPoints = 0;

        // 绘图
        private PlotModel breathPlotModel;
        private PlotModel bloodPlotModel;
        private LineSeries breathSeries;   // 呼吸信号
        private LineSeries bloodSeries;    // 血流信号
        private const int MaxDisplayPoints = 50000;

        // 采样率计算
        private Queue<DateTime> sampleTimes = new Queue<DateTime>();
        private const int SampleWindow = 1000;
        private double currentSamplingRate = 0;
        private Stopwatch dataStopwatch = new Stopwatch();
        private long lastDataCount = 0;

        // 滤波器
        private ButterworthBandpassFilter breathFilter;    // 呼吸滤波器
        private ButterworthBandpassFilter bloodFilter;     // 血流滤波器
        private double samplingRate = 4000; // 默认采样率，会动态调整

        // 性能计时器
        private DispatcherTimer updateTimer;

        public MainWindow()
        {
            InitializeComponent();

            // 初始化滤波器
            // 呼吸滤波器：0.1-0.5Hz
            breathFilter = new ButterworthBandpassFilter(0.1, 0.5, samplingRate, 4);
            // 血流滤波器：0.8-3.0Hz
            bloodFilter = new ButterworthBandpassFilter(0.8, 3.0, samplingRate, 4);

            InitializePlots();
            InitializeTimer();
            InitializeSliderEvents();
            RefreshPorts();
        }

        private void InitializePlots()
        {
            // === 初始化呼吸信号图表 ===
            breathPlotModel = new PlotModel
            {
                Title = "呼吸信号",
                Background = OxyColors.White,
                PlotAreaBorderColor = OxyColors.LightGray
            };

            // X轴 - 时间（秒）
            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,
                Title = "时间 (秒)",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0)
            });

            // Y轴 - 幅度
            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = "幅度",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                Minimum = -2,
                Maximum = 2
            });

            breathSeries = new LineSeries
            {
                Title = "呼吸信号",
                Color = OxyColor.FromRgb(30, 144, 255), // 蓝色
                StrokeThickness = 1.5,
                MarkerType = MarkerType.None
            };

            breathPlotModel.Series.Add(breathSeries);
            breathPlotView.Model = breathPlotModel;

            // === 初始化血流信号图表 ===
            bloodPlotModel = new PlotModel
            {
                Title = "血流信号",
                Background = OxyColors.White,
                PlotAreaBorderColor = OxyColors.LightGray
            };

            // X轴 - 时间（秒）
            bloodPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,
                Title = "时间 (秒)",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0)
            });

            // Y轴 - 幅度
            bloodPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = "幅度",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                Minimum = -5,
                Maximum = 5
            });

            bloodSeries = new LineSeries
            {
                Title = "血流信号",
                Color = OxyColor.FromRgb(220, 53, 69), // 红色
                StrokeThickness = 1.5,
                MarkerType = MarkerType.None
            };

            bloodPlotModel.Series.Add(bloodSeries);
            bloodPlotView.Model = bloodPlotModel;
        }

        private void InitializeTimer()
        {
            updateTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100) // 10Hz刷新
            };
            updateTimer.Tick += UpdateTimer_Tick;
        }

        private void InitializeSliderEvents()
        {
            // 呼吸滤波器滑块
            sliderBreathLowFreq.ValueChanged += (s, e) => {
                txtBreathLowFreq.Text = $"{sliderBreathLowFreq.Value:F2} Hz";
            };

            sliderBreathHighFreq.ValueChanged += (s, e) => {
                txtBreathHighFreq.Text = $"{sliderBreathHighFreq.Value:F2} Hz";
            };

            // 血流滤波器滑块
            sliderBloodLowFreq.ValueChanged += (s, e) => {
                txtBloodLowFreq.Text = $"{sliderBloodLowFreq.Value:F1} Hz";
            };

            sliderBloodHighFreq.ValueChanged += (s, e) => {
                txtBloodHighFreq.Text = $"{sliderBloodHighFreq.Value:F1} Hz";
            };
        }

        private void BtnApplyFilter_Click(object sender, RoutedEventArgs e)
        {
            // 获取呼吸滤波器参数
            double breathLowFreq = sliderBreathLowFreq.Value;
            double breathHighFreq = sliderBreathHighFreq.Value;

            // 获取血流滤波器参数
            double bloodLowFreq = sliderBloodLowFreq.Value;
            double bloodHighFreq = sliderBloodHighFreq.Value;

            // 验证频率范围
            if (breathLowFreq >= breathHighFreq)
            {
                MessageBox.Show("呼吸信号低截止频率必须小于高截止频率", "参数错误",
                              MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (bloodLowFreq >= bloodHighFreq)
            {
                MessageBox.Show("血流信号低截止频率必须小于高截止频率", "参数错误",
                              MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 更新滤波器参数
            double actualSamplingRate = currentSamplingRate > 0 ? currentSamplingRate : samplingRate;
            breathFilter.Reset(breathLowFreq, breathHighFreq, actualSamplingRate);
            bloodFilter.Reset(bloodLowFreq, bloodHighFreq, actualSamplingRate);

            // 重新处理缓冲区中的数据
            lock (dataLock)
            {
                breathFilteredBuffer.Clear();
                bloodFilteredBuffer.Clear();

                // 重新处理最近的原始数据
                if (rawDataBuffer.Count > 0)
                {
                    // 重置滤波器状态
                    breathFilter.Reset(breathLowFreq, breathHighFreq, actualSamplingRate);
                    bloodFilter.Reset(bloodLowFreq, bloodHighFreq, actualSamplingRate);

                    // 重新处理数据
                    int processCount = Math.Min(rawDataBuffer.Count, 10000);
                    for (int i = 0; i < processCount; i++)
                    {
                        double rawValue = rawDataBuffer[i].Y;
                        double breathFiltered = breathFilter.Process(rawValue);
                        double bloodFiltered = bloodFilter.Process(rawValue);
                        double time = rawDataBuffer[i].X;

                        breathFilteredBuffer.Add(new DataPoint(time, breathFiltered));
                        bloodFilteredBuffer.Add(new DataPoint(time, bloodFiltered));
                    }
                }
            }

            MessageBox.Show($"滤波器参数已更新\n呼吸: {breathLowFreq:F2}-{breathHighFreq:F2} Hz\n血流: {bloodLowFreq:F1}-{bloodHighFreq:F1} Hz",
                          "成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ClearOldData()
        {
            lock (dataLock)
            {
                if (rawDataBuffer.Count > 50000)
                {
                    int removeCount = rawDataBuffer.Count - 10000;
                    rawDataBuffer.RemoveRange(0, removeCount);
                    breathFilteredBuffer.RemoveRange(0, removeCount);
                    bloodFilteredBuffer.RemoveRange(0, removeCount);
                    Debug.WriteLine($"清理了 {removeCount} 个旧数据点");
                }
            }
        }

        private void UpdateTimer_Tick(object sender, EventArgs e)
        {
            UpdatePlots();
            UpdateStatistics();
            ClearOldData();
        }

        private void UpdatePlots()
        {
            lock (dataLock)
            {
                // 更新呼吸信号图表
                breathSeries.Points.Clear();
                if (breathFilteredBuffer.Count > 0)
                {
                    int startIndex = Math.Max(0, breathFilteredBuffer.Count - MaxDisplayPoints);
                    for (int i = startIndex; i < breathFilteredBuffer.Count; i++)
                    {
                        breathSeries.Points.Add(breathFilteredBuffer[i]);
                    }

                    // 自动调整Y轴范围
                    if (breathSeries.Points.Count > 10)
                    {
                        var yAxis = breathPlotModel.Axes[1];
                        double minY = breathSeries.Points.Min(p => p.Y);
                        double maxY = breathSeries.Points.Max(p => p.Y);

                        if (Math.Abs(maxY - minY) < 0.1)
                        {
                            yAxis.Minimum = -1;
                            yAxis.Maximum = 1;
                        }
                        else
                        {
                            double margin = Math.Max(Math.Abs(maxY - minY) * 0.2, 0.1);
                            yAxis.Minimum = minY - margin;
                            yAxis.Maximum = maxY + margin;
                        }
                    }
                }

                // 更新血流信号图表
                bloodSeries.Points.Clear();
                if (bloodFilteredBuffer.Count > 0)
                {
                    int startIndex = Math.Max(0, bloodFilteredBuffer.Count - MaxDisplayPoints);
                    for (int i = startIndex; i < bloodFilteredBuffer.Count; i++)
                    {
                        bloodSeries.Points.Add(bloodFilteredBuffer[i]);
                    }

                    // 自动调整Y轴范围
                    if (bloodSeries.Points.Count > 10)
                    {
                        var yAxis = bloodPlotModel.Axes[1];
                        double minY = bloodSeries.Points.Min(p => p.Y);
                        double maxY = bloodSeries.Points.Max(p => p.Y);

                        if (Math.Abs(maxY - minY) < 0.1)
                        {
                            yAxis.Minimum = -1;
                            yAxis.Maximum = 1;
                        }
                        else
                        {
                            double margin = Math.Max(Math.Abs(maxY - minY) * 0.2, 0.1);
                            yAxis.Minimum = minY - margin;
                            yAxis.Maximum = maxY + margin;
                        }
                    }
                }

                // 刷新图表
                breathPlotModel.InvalidatePlot(true);
                bloodPlotModel.InvalidatePlot(true);
            }
        }

        private void UpdateStatistics()
        {
            Dispatcher.Invoke(() =>
            {
                txtDataCount.Text = $"数据点数: {totalDataPoints:N0}";
                txtDataRate.Text = $"采样率: {currentSamplingRate:F0} Hz";
            });
        }

        private void RefreshPorts()
        {
            cmbPorts.Items.Clear();
            string[] ports = SerialPort.GetPortNames();
            foreach (string port in ports.OrderBy(p => p))
            {
                cmbPorts.Items.Add(port);
            }
            if (cmbPorts.Items.Count > 0)
            {
                cmbPorts.SelectedIndex = 0;
            }
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshPorts();
        }

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (serialPort == null || !serialPort.IsOpen)
            {
                await ConnectSerialPort();
            }
            else
            {
                await DisconnectSerialPort();
            }
        }

        private async Task ConnectSerialPort()
        {
            if (cmbPorts.SelectedItem == null)
            {
                MessageBox.Show("请选择串口", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                string portName = cmbPorts.SelectedItem.ToString();
                int baudRate = int.Parse((cmbBaudRate.SelectedItem as ComboBoxItem)?.Content.ToString());

                // 创建串口对象
                serialPort = new SerialPort(portName, baudRate)
                {
                    ReadBufferSize = 65536,
                    WriteBufferSize = 65536,
                    ReadTimeout = 1000,
                    WriteTimeout = 1000,
                    DataBits = 8,
                    Parity = Parity.None,
                    StopBits = StopBits.One,
                    Handshake = Handshake.None
                };

                serialPort.Open();

                // 重置统计信息
                lock (dataLock)
                {
                    rawDataBuffer.Clear();
                    breathFilteredBuffer.Clear();
                    bloodFilteredBuffer.Clear();
                    sampleTimes.Clear();
                    totalDataPoints = 0;
                    lastDataCount = 0;
                    currentSamplingRate = 0;
                }

                dataStopwatch.Restart();

                // 启动数据接收线程
                cts = new CancellationTokenSource();
                _ = Task.Run(() => ReceiveDataAsync(cts.Token));

                // 启动界面更新定时器
                updateTimer.Start();

                // 更新界面状态
                Dispatcher.Invoke(() =>
                {
                    btnConnect.Content = "断开";
                    btnConnect.Background = new SolidColorBrush(Color.FromRgb(220, 80, 80));
                    cmbPorts.IsEnabled = false;
                    cmbBaudRate.IsEnabled = false;
                });

                Debug.WriteLine($"连接到 {portName} @ {baudRate}bps");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"连接失败: {ex.Message}", "错误",
                              MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task DisconnectSerialPort()
        {
            try
            {
                cts?.Cancel();
                updateTimer.Stop();
                dataStopwatch.Stop();

                if (serialPort != null && serialPort.IsOpen)
                {
                    await Task.Delay(100);
                    serialPort.Close();
                    serialPort.Dispose();
                    serialPort = null;
                }

                Dispatcher.Invoke(() =>
                {
                    btnConnect.Content = "连接";
                    btnConnect.Background = new SolidColorBrush(Color.FromRgb(0, 122, 204));
                    cmbPorts.IsEnabled = true;
                    cmbBaudRate.IsEnabled = true;
                });

                Debug.WriteLine("已断开连接");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"断开失败: {ex.Message}", "错误",
                              MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task ReceiveDataAsync(CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[4096];
            StringBuilder lineBuffer = new StringBuilder();
            DateTime startTime = DateTime.Now;

            while (!cancellationToken.IsCancellationRequested &&
                   serialPort != null && serialPort.IsOpen)
            {
                try
                {
                    int bytesToRead = serialPort.BytesToRead;
                    if (bytesToRead == 0)
                    {
                        await Task.Delay(1);
                        continue;
                    }

                    // 读取数据
                    int bytesRead = Math.Min(bytesToRead, buffer.Length);
                    serialPort.Read(buffer, 0, bytesRead);
                    string data = Encoding.ASCII.GetString(buffer, 0, bytesRead);

                    // 处理数据行
                    lineBuffer.Append(data);
                    string allData = lineBuffer.ToString();

                    // 分割行
                    string[] lines = allData.Split(new[] { '\r', '\n' }, StringSplitOptions.None);

                    // 处理完整行
                    for (int i = 0; i < lines.Length - 1; i++)
                    {
                        string line = lines[i].Trim();
                        if (!string.IsNullOrEmpty(line))
                        {
                            ProcessDataLine(line, startTime);
                        }
                    }

                    // 保留不完整行
                    lineBuffer.Clear();
                    lineBuffer.Append(lines[lines.Length - 1]);

                    // 计算实时采样率
                    CalculateSamplingRate();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"数据接收错误: {ex.Message}");
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        await Task.Delay(100);
                    }
                }
            }
        }

        private void ProcessDataLine(string line, DateTime startTime)
        {
            try
            {
                // 清理数据
                string cleanLine = line.Trim();
                cleanLine = Regex.Replace(cleanLine, @"[^\x20-\x7E]", "");

                if (string.IsNullOrWhiteSpace(cleanLine)) return;

                // 尝试解析为数字
                if (double.TryParse(cleanLine, out double rawValue))
                {
                    DateTime currentTime = DateTime.Now;

                    lock (dataLock)
                    {
                        // 应用滤波器
                        double breathFiltered = breathFilter.Process(rawValue);
                        double bloodFiltered = bloodFilter.Process(rawValue);

                        // 计算时间（相对于开始时间）
                        double elapsedSeconds = (currentTime - startTime).TotalSeconds;

                        // 存储数据
                        rawDataBuffer.Add(new DataPoint(elapsedSeconds, rawValue));
                        breathFilteredBuffer.Add(new DataPoint(elapsedSeconds, breathFiltered));
                        bloodFilteredBuffer.Add(new DataPoint(elapsedSeconds, bloodFiltered));

                        totalDataPoints++;

                        // 记录采样时间
                        sampleTimes.Enqueue(currentTime);
                        if (sampleTimes.Count > SampleWindow)
                        {
                            sampleTimes.Dequeue();
                        }

                        // 限制缓冲区大小
                        if (rawDataBuffer.Count > 100000)
                        {
                            int removeCount = rawDataBuffer.Count - MaxDisplayPoints;
                            rawDataBuffer.RemoveRange(0, removeCount);
                            breathFilteredBuffer.RemoveRange(0, removeCount);
                            bloodFilteredBuffer.RemoveRange(0, removeCount);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"数据处理错误: {ex.Message}");
            }
        }

        private void CalculateSamplingRate()
        {
            lock (dataLock)
            {
                if (sampleTimes.Count >= 2)
                {
                    var times = sampleTimes.ToArray();
                    double totalSeconds = (times[times.Length - 1] - times[0]).TotalSeconds;

                    if (totalSeconds > 0)
                    {
                        currentSamplingRate = (sampleTimes.Count - 1) / totalSeconds;
                    }
                }

                // 备选计算方法：基于数据增长速率
                if (dataStopwatch.Elapsed.TotalSeconds > 0.1)
                {
                    double elapsedSeconds = dataStopwatch.Elapsed.TotalSeconds;
                    long newDataCount = totalDataPoints;
                    long dataIncrement = newDataCount - lastDataCount;

                    if (elapsedSeconds > 0 && dataIncrement > 0)
                    {
                        double instantRate = dataIncrement / elapsedSeconds;

                        // 平滑采样率显示
                        if (currentSamplingRate == 0)
                        {
                            currentSamplingRate = instantRate;
                        }
                        else
                        {
                            // 低通滤波平滑
                            currentSamplingRate = 0.7 * currentSamplingRate + 0.3 * instantRate;
                        }
                    }

                    lastDataCount = newDataCount;
                    dataStopwatch.Restart();
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            cts?.Cancel();
            serialPort?.Close();
            serialPort?.Dispose();
        }

        #region 巴特沃斯带通滤波器
        public class ButterworthBandpassFilter
        {
            private readonly ButterworthSecondOrderFilter filter1;
            private readonly ButterworthSecondOrderFilter filter2;
            private double _samplingFrequency;

            public double SamplingFrequency => _samplingFrequency;

            public ButterworthBandpassFilter(double lowCutoff, double highCutoff, double samplingFrequency, int order)
            {
                if (order % 2 != 0) throw new ArgumentException("阶数必须为偶数");
                _samplingFrequency = samplingFrequency;
                (filter1, filter2) = DesignFilters(lowCutoff, highCutoff, samplingFrequency);
            }

            private (ButterworthSecondOrderFilter, ButterworthSecondOrderFilter) DesignFilters(
                double lowCutoff, double highCutoff, double samplingFrequency)
            {
                double omegaL = 2 * Math.PI * lowCutoff;
                double omegaH = 2 * Math.PI * highCutoff;
                double t = 1.0 / samplingFrequency;
                double tanOmegaLT = Math.Tan(omegaL * t / 2);
                double tanOmegaHT = Math.Tan(omegaH * t / 2);
                double B = tanOmegaHT - tanOmegaLT;
                double A = tanOmegaLT * tanOmegaHT;
                double a0 = 1 + B + A;

                var filter1 = new ButterworthSecondOrderFilter(
                    b0: B / a0,
                    b1: 0,
                    b2: -B / a0,
                    a1: 2 * (A - 1) / a0,
                    a2: (1 - B + A) / a0
                );

                var filter2 = new ButterworthSecondOrderFilter(
                    b0: B / a0,
                    b1: 0,
                    b2: -B / a0,
                    a1: 2 * (A - 1) / a0,
                    a2: (1 - B + A) / a0
                );

                return (filter1, filter2);
            }

            public double Process(double input)
            {
                double stage1 = filter1.Process(input);
                double stage2 = filter2.Process(stage1);
                return stage2;
            }

            public void Reset(double lowCutoff, double highCutoff, double samplingFrequency)
            {
                _samplingFrequency = samplingFrequency;
                var (newFilter1, newFilter2) = DesignFilters(lowCutoff, highCutoff, samplingFrequency);

                filter1.CopyCoefficientsFrom(newFilter1);
                filter2.CopyCoefficientsFrom(newFilter2);
                filter1.ResetState();
                filter2.ResetState();
            }
        }

        private class ButterworthSecondOrderFilter
        {
            private double b0, b1, b2;
            private double a1, a2;
            private double x1, x2, y1, y2;

            public ButterworthSecondOrderFilter(double b0, double b1, double b2, double a1, double a2)
            {
                this.b0 = b0;
                this.b1 = b1;
                this.b2 = b2;
                this.a1 = a1;
                this.a2 = a2;
                x1 = x2 = y1 = y2 = 0;
            }

            public double Process(double input)
            {
                double output = b0 * input + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1;
                x1 = input;
                y2 = y1;
                y1 = output;
                return output;
            }

            public void CopyCoefficientsFrom(ButterworthSecondOrderFilter source)
            {
                b0 = source.b0;
                b1 = source.b1;
                b2 = source.b2;
                a1 = source.a1;
                a2 = source.a2;
            }

            public void ResetState()
            {
                x1 = x2 = y1 = y2 = 0;
            }
        }
        #endregion
    }
}