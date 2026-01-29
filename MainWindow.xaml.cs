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
using System.Windows.Input;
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

        // 数据缓冲区
        private List<DataPoint> rawDataBuffer = new List<DataPoint>(100000);
        private List<DataPoint> downsampledBuffer = new List<DataPoint>(100000);
        private List<DataPoint> breathFilteredBuffer = new List<DataPoint>(100000);
        private List<DataPoint> bloodFilteredBuffer = new List<DataPoint>(100000);
        private long totalDataPoints = 0;

        // 降采样参数
        private const int DownsampleFactor = 200;
        private List<double> downsampleAccumulator = new List<double>();
        private DateTime downsampleStartTime = DateTime.Now;

        // 绘图
        private PlotModel breathPlotModel;
        private PlotModel bloodPlotModel;
        private LineSeries breathSeries;
        private LineSeries bloodSeries;
        private const int MaxDisplayPoints = 10000;

        // 坐标轴固定范围
        private double breathXMin = 0;
        private double breathXMax = 30; // 默认显示30秒
        private double breathYMin = -5;
        private double breathYMax = 5;

        private double bloodXMin = 0;
        private double bloodXMax = 30; // 默认显示30秒
        private double bloodYMin = -5;
        private double bloodYMax = 5;

        // 显示窗口和缩放参数
        private double breathDisplayWindow = 30; // 呼吸信号显示窗口大小（秒）
        private double bloodDisplayWindow = 30;  // 血流信号显示窗口大小（秒）

        // Y轴缩放参数 - 存储Y轴的缩放中心和范围
        private double breathYCenter = 0;  // Y轴中心点
        private double breathYRange = 10;   // Y轴范围 (从-2到2，范围是4)
        private double bloodYCenter = 0;   // Y轴中心点
        private double bloodYRange = 10;   // Y轴范围 (从-5到5，范围是10)

        // 采样率计算
        private Queue<DateTime> sampleTimes = new Queue<DateTime>();
        private const int SampleWindow = 1000;
        private double currentSamplingRate = 0;
        private Stopwatch dataStopwatch = new Stopwatch();
        private long lastDataCount = 0;

        // 滤波器
        private ButterworthBandpassFilter breathFilter;
        private ButterworthBandpassFilter bloodFilter;
        private const double DownsampledRate = 20.0;

        // 性能计时器
        private DispatcherTimer updateTimer;

        public MainWindow()
        {
            InitializeComponent();

            // 初始化滤波器
            breathFilter = new ButterworthBandpassFilter(0.1, 0.5, DownsampledRate, 4);
            bloodFilter = new ButterworthBandpassFilter(0.8, 3.0, DownsampledRate, 4);

            InitializePlots();
            InitializeTimer();
            InitializeSliderEvents();
            InitializeMouseWheelZoom();
            RefreshPorts();
        }

        private void InitializePlots()
        {
            // === 初始化呼吸信号图表 ===
            breathPlotModel = new PlotModel
            {
                Title = "呼吸信号",
                Background = OxyColors.White,
                PlotAreaBorderColor = OxyColors.LightGray,
                IsLegendVisible = false
            };

            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,
                Title = "时间 (秒)",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用X轴平移
                IsZoomEnabled = false, // 禁用X轴缩放
                MinimumRange = 0.1,
                MajorStep = 1,              // 主刻度间隔1秒
                StringFormat = "0"          // 格式化为整数
            });

            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = "幅度",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用Y轴平移
                IsZoomEnabled = false, // 禁用Y轴缩放
                MinimumRange = 0.1
            });

            breathSeries = new LineSeries
            {
                Title = "呼吸信号",
                Color = OxyColor.FromRgb(30, 144, 255),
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
                PlotAreaBorderColor = OxyColors.LightGray,
                IsLegendVisible = false
            };

            bloodPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,
                Title = "时间 (秒)",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用X轴平移
                IsZoomEnabled = false, // 禁用X轴缩放
                MinimumRange = 0.1,
                // 添加这两行：
                MajorStep = 1,              // 主刻度间隔1秒
                StringFormat = "0"          // 格式化为整数
            });

            bloodPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = "幅度",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用Y轴平移
                IsZoomEnabled = false, // 禁用Y轴缩放
                MinimumRange = 0.1
            });

            bloodSeries = new LineSeries
            {
                Title = "血流信号",
                Color = OxyColor.FromRgb(220, 53, 69),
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
            sliderBreathLowFreq.ValueChanged += (s, e) => {
                txtBreathLowFreq.Text = $"{sliderBreathLowFreq.Value:F2} Hz";
            };

            sliderBreathHighFreq.ValueChanged += (s, e) => {
                txtBreathHighFreq.Text = $"{sliderBreathHighFreq.Value:F2} Hz";
            };

            sliderBloodLowFreq.ValueChanged += (s, e) => {
                txtBloodLowFreq.Text = $"{sliderBloodLowFreq.Value:F1} Hz";
            };

            sliderBloodHighFreq.ValueChanged += (s, e) => {
                txtBloodHighFreq.Text = $"{sliderBloodHighFreq.Value:F1} Hz";
            };
        }

        private void InitializeMouseWheelZoom()
        {
            // 配置PlotView的鼠标滚轮缩放行为
            breathPlotView.MouseWheel += PlotView_MouseWheel;
            bloodPlotView.MouseWheel += PlotView_MouseWheel;

            // 添加双击重置
            breathPlotView.MouseDoubleClick += (s, e) => ResetZoom(true);
            bloodPlotView.MouseDoubleClick += (s, e) => ResetZoom(false);
        }

        private void PlotView_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            var plotView = sender as OxyPlot.Wpf.PlotView;
            if (plotView == null) return;

            // 确定是哪个图表
            bool isBreathChart = plotView == breathPlotView;
            var plotModel = isBreathChart ? breathPlotModel : bloodPlotModel;

            if (plotModel == null) return;

            // 计算缩放因子（滚轮向上放大，向下缩小）
            double zoomFactor = e.Delta > 0 ? 0.8 : 1.25;

            // 获取Y轴
            var yAxis = plotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Left) as LinearAxis;
            if (yAxis == null) return;

            // 获取鼠标位置对应的数据坐标
            var position = e.GetPosition(plotView);
            double mouseY = yAxis.InverseTransform(position.Y);

            if (isBreathChart)
            {
                // *** 不再修改X轴窗口大小，固定为60秒 ***
                // breathDisplayWindow *= zoomFactor;  // 删除或注释掉这行

                // 只对Y轴进行缩放
                double currentRange = breathYRange;
                double newRange = currentRange * zoomFactor;
                newRange = Math.Max(0.1, Math.Min(100, newRange));

                double currentMin = breathYCenter - breathYRange / 2;
                double currentMax = breathYCenter + breathYRange / 2;
                double centerRatio = (mouseY - currentMin) / currentRange;

                breathYCenter = mouseY - newRange / 2 + newRange * centerRatio;
                breathYRange = newRange;
            }
            else
            {
                // *** 不再修改X轴窗口大小，固定为60秒 ***
                // bloodDisplayWindow *= zoomFactor;  // 删除或注释掉这行

                // 只对Y轴进行缩放
                double currentRange = bloodYRange;
                double newRange = currentRange * zoomFactor;
                newRange = Math.Max(0.1, Math.Min(100, newRange));

                double currentMin = bloodYCenter - bloodYRange / 2;
                double currentMax = bloodYCenter + bloodYRange / 2;
                double centerRatio = (mouseY - currentMin) / currentRange;

                bloodYCenter = mouseY - newRange / 2 + newRange * centerRatio;
                bloodYRange = newRange;
            }

            // 阻止事件继续传递
            e.Handled = true;
        }

        private void ResetZoom(bool isBreathChart)
        {
            if (isBreathChart)
            {

                breathYCenter = 0;
                breathYRange = 4;
            }
            else
            {

                bloodYCenter = 0;
                bloodYRange = 10;
            }
        }

        private void BtnApplyFilter_Click(object sender, RoutedEventArgs e)
        {
            // 获取滤波器参数
            double breathLowFreq = sliderBreathLowFreq.Value;
            double breathHighFreq = sliderBreathHighFreq.Value;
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
            breathFilter.Reset(breathLowFreq, breathHighFreq, DownsampledRate);
            bloodFilter.Reset(bloodLowFreq, bloodHighFreq, DownsampledRate);

            // 重新处理缓冲区中的数据
            lock (dataLock)
            {
                breathFilteredBuffer.Clear();
                bloodFilteredBuffer.Clear();

                if (downsampledBuffer.Count > 0)
                {
                    breathFilter.Reset(breathLowFreq, breathHighFreq, DownsampledRate);
                    bloodFilter.Reset(bloodLowFreq, bloodHighFreq, DownsampledRate);

                    int processCount = Math.Min(downsampledBuffer.Count, 5000);
                    for (int i = 0; i < processCount; i++)
                    {
                        double downsampledValue = downsampledBuffer[i].Y;
                        double breathFiltered = breathFilter.Process(downsampledValue);
                        double bloodFiltered = bloodFilter.Process(downsampledValue);
                        double time = downsampledBuffer[i].X;

                        breathFilteredBuffer.Add(new DataPoint(time, breathFiltered));
                        bloodFilteredBuffer.Add(new DataPoint(time, bloodFiltered));
                    }
                }
            }

            MessageBox.Show($"滤波器参数已更新\n呼吸: {breathLowFreq:F2}-{breathHighFreq:F2} Hz\n血流: {bloodLowFreq:F1}-{bloodHighFreq:F1} Hz\n采样率: 20Hz",
                          "成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>
        /// 降采样处理
        /// </summary>
        private void ProcessDownsample(double rawValue, DateTime timestamp)
        {
            downsampleAccumulator.Add(rawValue);

            if (downsampleAccumulator.Count >= DownsampleFactor)
            {
                double average = downsampleAccumulator.Average();
                double elapsedSeconds = (timestamp - downsampleStartTime).TotalSeconds;

                lock (dataLock)
                {
                    downsampledBuffer.Add(new DataPoint(elapsedSeconds, average));

                    double breathFiltered = breathFilter.Process(average);
                    double bloodFiltered = bloodFilter.Process(average);

                    breathFilteredBuffer.Add(new DataPoint(elapsedSeconds, breathFiltered));
                    bloodFilteredBuffer.Add(new DataPoint(elapsedSeconds, bloodFiltered));

                    if (downsampledBuffer.Count > 20000)
                    {
                        int removeCount = downsampledBuffer.Count - 10000;
                        downsampledBuffer.RemoveRange(0, removeCount);
                        breathFilteredBuffer.RemoveRange(0, removeCount);
                        bloodFilteredBuffer.RemoveRange(0, removeCount);
                    }
                }

                downsampleAccumulator.Clear();
            }
        }

        private void ClearOldData()
        {
            lock (dataLock)
            {
                if (rawDataBuffer.Count > 100000)
                {
                    int removeCount = rawDataBuffer.Count - 50000;
                    rawDataBuffer.RemoveRange(0, removeCount);
                }

                if (downsampledBuffer.Count > 20000)
                {
                    int removeCount = downsampledBuffer.Count - 10000;
                    downsampledBuffer.RemoveRange(0, removeCount);
                    breathFilteredBuffer.RemoveRange(0, removeCount);
                    bloodFilteredBuffer.RemoveRange(0, removeCount);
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
                if (breathFilteredBuffer.Count > 0)
                {
                    double latestTime = breathFilteredBuffer.Last().X;
                    double startTime = Math.Max(0, latestTime - breathDisplayWindow);

                    var breathXAxis = breathPlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom) as LinearAxis;
                    var breathYAxis = breathPlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Left) as LinearAxis;

                    if (breathXAxis != null)
                    {
                        breathXAxis.Minimum = startTime;
                        breathXAxis.Maximum = latestTime;
                    }

                    if (breathYAxis != null)
                    {
                        // 使用存储的Y轴范围参数
                        breathYAxis.Minimum = breathYCenter - breathYRange / 2;
                        breathYAxis.Maximum = breathYCenter + breathYRange / 2;
                    }

                    // 更新数据
                    breathSeries.Points.Clear();
                    double cutoffTime = latestTime - breathDisplayWindow;
                    foreach (var point in breathFilteredBuffer)
                    {
                        if (point.X >= cutoffTime)
                        {
                            breathSeries.Points.Add(point);
                        }
                    }
                }

                // 更新血流信号图表
                if (bloodFilteredBuffer.Count > 0)
                {
                    double latestTime = bloodFilteredBuffer.Last().X;
                    double startTime = Math.Max(0, latestTime - bloodDisplayWindow);

                    var bloodXAxis = bloodPlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom) as LinearAxis;
                    var bloodYAxis = bloodPlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Left) as LinearAxis;

                    if (bloodXAxis != null)
                    {
                        bloodXAxis.Minimum = startTime;
                        bloodXAxis.Maximum = latestTime;
                    }

                    if (bloodYAxis != null)
                    {
                        // 使用存储的Y轴范围参数
                        bloodYAxis.Minimum = bloodYCenter - bloodYRange / 2;
                        bloodYAxis.Maximum = bloodYCenter + bloodYRange / 2;
                    }

                    // 更新数据
                    bloodSeries.Points.Clear();
                    double cutoffTime = latestTime - bloodDisplayWindow;
                    foreach (var point in bloodFilteredBuffer)
                    {
                        if (point.X >= cutoffTime)
                        {
                            bloodSeries.Points.Add(point);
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
                txtDataCount.Text = $"原始点数: {totalDataPoints:N0}";
                txtDataRate.Text = $"原始采样率: {currentSamplingRate:F0} Hz";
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
                    downsampledBuffer.Clear();
                    breathFilteredBuffer.Clear();
                    bloodFilteredBuffer.Clear();
                    downsampleAccumulator.Clear();
                    sampleTimes.Clear();
                    totalDataPoints = 0;
                    lastDataCount = 0;
                    currentSamplingRate = 0;
                }

                downsampleStartTime = DateTime.Now;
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

                    int bytesRead = Math.Min(bytesToRead, buffer.Length);
                    serialPort.Read(buffer, 0, bytesRead);
                    string data = Encoding.ASCII.GetString(buffer, 0, bytesRead);

                    lineBuffer.Append(data);
                    string allData = lineBuffer.ToString();
                    string[] lines = allData.Split(new[] { '\r', '\n' }, StringSplitOptions.None);

                    for (int i = 0; i < lines.Length - 1; i++)
                    {
                        string line = lines[i].Trim();
                        if (!string.IsNullOrEmpty(line))
                        {
                            ProcessDataLine(line, startTime);
                        }
                    }

                    lineBuffer.Clear();
                    lineBuffer.Append(lines[lines.Length - 1]);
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
                string cleanLine = line.Trim();
                cleanLine = Regex.Replace(cleanLine, @"[^\x20-\x7E]", "");

                if (string.IsNullOrWhiteSpace(cleanLine)) return;

                if (double.TryParse(cleanLine, out double rawValue))
                {
                    DateTime currentTime = DateTime.Now;

                    lock (dataLock)
                    {
                        double elapsedSeconds = (currentTime - startTime).TotalSeconds;
                        rawDataBuffer.Add(new DataPoint(elapsedSeconds, rawValue));
                        ProcessDownsample(rawValue, currentTime);
                        totalDataPoints++;

                        sampleTimes.Enqueue(currentTime);
                        if (sampleTimes.Count > SampleWindow)
                        {
                            sampleTimes.Dequeue();
                        }

                        if (rawDataBuffer.Count > 100000)
                        {
                            int removeCount = rawDataBuffer.Count - MaxDisplayPoints * 5;
                            rawDataBuffer.RemoveRange(0, removeCount);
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

                if (dataStopwatch.Elapsed.TotalSeconds > 0.1)
                {
                    double elapsedSeconds = dataStopwatch.Elapsed.TotalSeconds;
                    long newDataCount = totalDataPoints;
                    long dataIncrement = newDataCount - lastDataCount;

                    if (elapsedSeconds > 0 && dataIncrement > 0)
                    {
                        double instantRate = dataIncrement / elapsedSeconds;

                        if (currentSamplingRate == 0)
                        {
                            currentSamplingRate = instantRate;
                        }
                        else
                        {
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