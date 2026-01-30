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
        private SerialPort serialPort;  // 串口实例，负责与硬件的串口数据收发
        private CancellationTokenSource cts;  // 取消令牌源，用于停止数据接收任务
        private readonly object dataLock = new object();  // 数据缓冲区锁，dataLock为只读对象，保证多线程（串口接收线程 / UI 更新线程）操作缓冲区时的线程安全；

        // 数据缓冲区
        private List<DataPoint> rawDataBuffer = new List<DataPoint>(100000);  // 存储原始数据点
        private List<DataPoint> downsampledBuffer = new List<DataPoint>(100000);     // 存储降采样后的数据点
        private List<DataPoint> breathFilteredBuffer = new List<DataPoint>(100000);  // 存储滤波后的呼吸信号数据点
        private List<DataPoint> bloodFilteredBuffer = new List<DataPoint>(100000);   // 存储滤波后的血流信号数据点
        private long totalDataPoints = 0;   // 统计接收到的总数据点数

        // 降采样参数
        private const int DownsampleFactor = 200;   // 降采样因子，原始采样率假设为4000Hz，降采样到20Hz
        private List<double> downsampleAccumulator = new List<double>();  // 用于累积降采样数据点，缓存原始数据点以计算平均值
        private DateTime downsampleStartTime = DateTime.Now;   // 降采样起始时间，用于计算降采样数据点的时间戳

        // 绘图
        private PlotModel breathPlotModel;   //呼吸信号图表模型
        private PlotModel bloodPlotModel;    //血流信号图表模型
        private LineSeries breathSeries;    // 呼吸信号数据序列
        private LineSeries bloodSeries;    // 血流信号数据序列
        private const int MaxDisplayPoints = 10000;   // 图表最大显示数据点数（20*500s）

        // 坐标轴固定范围
        private double breathXMin = 0;    // X轴最小值
        private double breathXMax = 30; // 默认显示30秒
        private double breathYMin = -5;  // Y轴最小值
        private double breathYMax = 5;   // Y轴最大值

        private double bloodXMin = 0;   // X轴最小值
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
        private Queue<DateTime> sampleTimes = new Queue<DateTime>();  // 存储采样时间戳
        private const int SampleWindow = 1000;    // 采样率计算窗口大小（最近1000个样本点）
        private double currentSamplingRate = 0;    // 当前计算得到的采样率
        private Stopwatch dataStopwatch = new Stopwatch();// 用于计算采样率的计时器，高精度计时器（备选采样率计算）
        private long lastDataCount = 0;  // 上次采样率计算时的数据点计数（备选采样率计算）

        // 滤波器
        private ButterworthBandpassFilter breathFilter;  // 呼吸信号滤波器
        private ButterworthBandpassFilter bloodFilter;  // 血流信号滤波器
        private const double DownsampledRate = 20.0;   // 降采样后固定采样率20Hz（关键常量）

        // 性能计时器
        private DispatcherTimer updateTimer;  // 界面更新定时器（用于UI线程刷新）

        public MainWindow()
        {
            InitializeComponent();

            // 初始化滤波器
            breathFilter = new ButterworthBandpassFilter(0.1, 0.5, DownsampledRate, 4);
            bloodFilter = new ButterworthBandpassFilter(0.8, 3.0, DownsampledRate, 4);

            InitializePlots();// 初始化图表
            InitializeTimer();// 初始化定时器
            InitializeSliderEvents();// 初始化滑块事件
            InitializeMouseWheelZoom();// 初始化鼠标滚轮缩放
            RefreshPorts();//   刷新串口列表
        }
        #region 初始化图表
        private void InitializePlots()
        {
            // === 初始化呼吸信号图表 ===
            breathPlotModel = new PlotModel
            {
                Title = "呼吸信号",
                Background = OxyColors.White,
                PlotAreaBorderColor = OxyColors.LightGray,
                IsLegendVisible = false  // 不显示图例
            };

            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Bottom,  // X轴位置
                Title = "时间 (秒)",
                MajorGridlineStyle = LineStyle.Solid,  // 主网格线样式，实现
                MinorGridlineStyle = LineStyle.None,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用X轴平移
                IsZoomEnabled = false, // 禁用X轴缩放
                MinimumRange = 0.1,  // 最小范围，防止过度缩放
                MajorStep = 1,              // 主刻度间隔1秒
                StringFormat = "0"          // 格式化为整数
            });

            breathPlotModel.Axes.Add(new LinearAxis
            {
                Position = AxisPosition.Left,
                Title = "幅度",
                MajorGridlineStyle = LineStyle.Solid,
                MinorGridlineStyle = LineStyle.None,
                MajorGridlineColor = OxyColor.FromArgb(40, 0, 0, 0),
                MinorGridlineColor = OxyColor.FromArgb(20, 0, 0, 0),
                IsPanEnabled = false,  // 禁用Y轴平移
                IsZoomEnabled = false, // 禁用Y轴缩放
                MinimumRange = 0.1,  // 最小范围，防止过度缩放
            });

            breathSeries = new LineSeries
            {
                Title = "呼吸信号",
                Color = OxyColor.FromRgb(30, 144, 255),
                StrokeThickness = 1.5,
                MarkerType = MarkerType.None// 无标记点，提升性能
            };
            breathPlotModel.Series.Add(breathSeries);  // 添加数据序列到图表模型
            breathPlotView.Model = breathPlotModel;   // 绑定图表模型到PlotView控件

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
        #endregion
        #region 初始化DispatcherTimer
        private void InitializeTimer()
        {
            updateTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100) // 10Hz刷新
            };
            updateTimer.Tick += UpdateTimer_Tick;  // 绑定Tick事件处理程序
        }
        /// <summary>
        /// 保证所有界面操作在 UI 线程执行，避免跨线程异常。
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void UpdateTimer_Tick(object sender, EventArgs e)
        {
            UpdatePlots();  // 更新图表数据
            UpdateStatistics();// 更新统计信息
            ClearOldData();// 清理旧数据
        }
        private void UpdatePlots()
        {
            lock (dataLock)  //加锁：避免绘图时串口线程写入数据，导致数据不完整
            {
                // 更新呼吸信号图表
                if (breathFilteredBuffer.Count > 0)
                {
                    double latestTime = breathFilteredBuffer.Last().X;  // 获取最新时间戳
                    double startTime = Math.Max(0, latestTime - breathDisplayWindow);// 计算显示窗口的起始时间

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
                    double cutoffTime = latestTime - breathDisplayWindow;  // 计算裁剪时间点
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
        /// <summary>
        /// 数据缓冲区清理，防止内存泄漏
        /// </summary>
        private void ClearOldData()
        {
            lock (dataLock)
            {
                // 限制原始数据缓冲区大小：超过100000个点时，保留最近50000个，避免内存泄漏
                if (rawDataBuffer.Count > 100000)
                {
                    int removeCount = rawDataBuffer.Count - 50000;
                    rawDataBuffer.RemoveRange(0, removeCount);
                }
                // 限制降采样缓冲区大小：超过20000个点时，保留最近10000个，避免内存泄漏
                if (downsampledBuffer.Count > 20000)
                {
                    int removeCount = downsampledBuffer.Count - 10000;
                    downsampledBuffer.RemoveRange(0, removeCount);
                    breathFilteredBuffer.RemoveRange(0, removeCount);
                    bloodFilteredBuffer.RemoveRange(0, removeCount);
                }
            }
        }


        #endregion
        #region 初始化滑块事件,滤波器参数滑块绑定ValueChanged事件，实时更新右侧文本框的频率显示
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
        #endregion
        #region 初始化鼠标滚轮缩放
        private void InitializeMouseWheelZoom()
        {
            // 为两个PlotView绑定鼠标滚轮缩放事件（共用一个处理方法）
            breathPlotView.MouseWheel += PlotView_MouseWheel;  
            bloodPlotView.MouseWheel += PlotView_MouseWheel;
            //为两个PlotView绑定双击事件，分别重置对应图表的Y轴缩放（匿名委托区分图表,直接传递是否为呼吸图表参数）
            breathPlotView.MouseDoubleClick += (s, e) => ResetZoom(true);
            bloodPlotView.MouseDoubleClick += (s, e) => ResetZoom(false);
        }
        /// <summary>
        /// 鼠标滚动缩放事件处理
        /// </summary>
        /// <param name="sender">事件触发源对象，所有事件处理方法的默认第一个参数</param>
        /// <param name="e"> </param>
        private void PlotView_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            //确定当前触发鼠标滚轮事件的控件是哪个（呼吸图表 / 血流图表的 PlotView）；
            var plotView = sender as OxyPlot.Wpf.PlotView;  //类型转换语句，将sender转换为具体的PlotView类型，确保sender是PlotView控件
            if (plotView == null) return;  //非plotview控件，直接返回null,不报错

            // 确定是哪个图表
           
            bool isBreathChart = plotView == breathPlotView;
            var plotModel = isBreathChart ? breathPlotModel : bloodPlotModel;  // 获取对应的PlotModel，根据isBreathChart布尔值选择呼吸图表模型或血流图表模型

            if (plotModel == null) return;  // 图表模型为空，直接返回

            // 计算缩放因子（滚轮向上放大，向下缩小）
            double zoomFactor = e.Delta > 0 ? 0.5 : 1.25;

            // 获取Y轴左侧，用于计算鼠标位置对应的数据坐标.FirstOrDefault方法：获取筛选结果的第一个元素（无结果返回 null）
            LinearAxis?yAxis = plotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Left) as LinearAxis;  
            if (yAxis == null) return;

            //  关键：将鼠标屏幕坐标转换为Y轴的数据坐标（实现「以鼠标位置为中心缩放」）
            var position = e.GetPosition(plotView);  // 获取鼠标在PlotView控件内的屏幕坐标
            double mouseY = yAxis.InverseTransform(position.Y);  // 将屏幕坐标转换为Y轴数据坐标

            if (isBreathChart)
            {
               
                // 只对Y轴进行缩放
                double currentRange = breathYRange;// 当前Y轴范围
                double newRange = currentRange * zoomFactor;  // 计算新的Y轴范围,乘以缩放因子
                newRange = Math.Max(0.1, Math.Min(100, newRange));  // 限制新的范围在0.1到100之间,防止过度缩放

                double currentMin = breathYCenter - breathYRange / 2;  // 当前Y轴最小值
                double currentMax = breathYCenter + breathYRange / 2;  // 当前Y轴最大值
                double centerRatio = (mouseY - currentMin) / currentRange;  // 计算鼠标位置在当前范围内的比例

                breathYCenter = mouseY - newRange / 2 + newRange * centerRatio;  // 计算新的Y轴中心点
                breathYRange = newRange;  // 更新Y轴范围
            }
            else
            {
               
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
        /// <summary>
        /// 双击重置Y轴缩放
        /// </summary>
        /// <param name="isBreathChart"></param>
        private void ResetZoom(bool isBreathChart)
        {
            if (isBreathChart)
            {
                breathYCenter = 0;
                breathYRange = 10;
            }
            else
            {

                bloodYCenter = 0;
                bloodYRange = 10;
            }
        }
        #endregion
        #region 滤波器参数应用按钮事件
        private void BtnApplyFilter_Click(object sender, RoutedEventArgs e)
        {
            // 获取滤波器参数
            double breathLowFreq = sliderBreathLowFreq.Value;// 呼吸信号低截止频率
            double breathHighFreq = sliderBreathHighFreq.Value;// 呼吸信号高截止频率
            double bloodLowFreq = sliderBloodLowFreq.Value;  // 血流信号低截止频率
            double bloodHighFreq = sliderBloodHighFreq.Value; // 血流信号高截止频率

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

            // 更新滤波器参数，重新初始化滤波器，基于降采样后的固定采样率20Hz
            breathFilter.Reset(breathLowFreq, breathHighFreq, DownsampledRate);
            bloodFilter.Reset(bloodLowFreq, bloodHighFreq, DownsampledRate);

            // 加锁重新处理历史数据：从降采样缓冲区读取（核心升级，而非原始缓冲区）
            lock (dataLock)
            {
                breathFilteredBuffer.Clear();
                bloodFilteredBuffer.Clear();

                if (downsampledBuffer.Count > 0)
                {
                    breathFilter.Reset(breathLowFreq, breathHighFreq, DownsampledRate);
                    bloodFilter.Reset(bloodLowFreq, bloodHighFreq, DownsampledRate);

                    int processCount = Math.Min(downsampledBuffer.Count, 5000);// 限制处理最近5000个点，提升性能
                    for (int i = 0; i < processCount; i++)
                    {
                        double downsampledValue = downsampledBuffer[i].Y;  // 读取降采样后的数据点
                        double breathFiltered = breathFilter.Process(downsampledValue);  // 重新滤波呼吸
                        double bloodFiltered = bloodFilter.Process(downsampledValue);  // 重新滤波血流
                        double time = downsampledBuffer[i].X;  // 时间戳保持不变

                        breathFilteredBuffer.Add(new DataPoint(time, breathFiltered));
                        bloodFilteredBuffer.Add(new DataPoint(time, bloodFiltered));
                    }
                }
            }

            MessageBox.Show($"滤波器参数已更新\n呼吸: {breathLowFreq:F2}-{breathHighFreq:F2} Hz\n血流: {bloodLowFreq:F1}-{bloodHighFreq:F1} Hz\n采样率: 20Hz",
                          "成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        #endregion
        /// <summary>
        /// 降采样处理
        /// </summary>
        private void ProcessDownsample(double rawValue, DateTime timestamp)
        {
            downsampleAccumulator.Add(rawValue); // 累积原始数据点
            // 当累积的点数达到降采样因子的条件时，计算平均值并存储
            if (downsampleAccumulator.Count >= DownsampleFactor)
            {
                double average = downsampleAccumulator.Average();  // 计算平均值
                double elapsedSeconds = (timestamp - downsampleStartTime).TotalSeconds;  // 计算降采样数据点的时间戳    

                lock (dataLock)  // 加锁存储降采样数据和滤波数据
                {
                    // 存储降采样数据点到降采样缓冲区
                    downsampledBuffer.Add(new DataPoint(elapsedSeconds, average));

                    double breathFiltered = breathFilter.Process(average);  //对降采样数据进行呼吸滤波
                    double bloodFiltered = bloodFilter.Process(average);  // 对降采样数据进行血流滤波

                    breathFilteredBuffer.Add(new DataPoint(elapsedSeconds, breathFiltered));  // 存储呼吸滤波后的呼吸数据点
                    bloodFilteredBuffer.Add(new DataPoint(elapsedSeconds, bloodFiltered));  // 存储血流滤波后的血流数据点
                    // 限制降采样缓冲区大小：超过20000个点时，保留最近10000个，避免内存泄漏
                    if (downsampledBuffer.Count > 20000)
                    {
                        int removeCount = downsampledBuffer.Count - 10000;
                        downsampledBuffer.RemoveRange(0, removeCount);
                        breathFilteredBuffer.RemoveRange(0, removeCount);
                        bloodFilteredBuffer.RemoveRange(0, removeCount);
                    }
                }
                // 重置累积器，准备下一个降采样周期
                downsampleAccumulator.Clear();
            }
        }

        #region 串口连接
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
                    ReadBufferSize = 65536,  //64KB缓冲区，防止数据丢失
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
                cts = new CancellationTokenSource();  // 创建取消令牌源
                _ = Task.Run(() => ReceiveDataAsync(cts.Token));  // 启动数据接收任务

                // 启动界面更新定时器
                updateTimer.Start();

                // 更新界面状态
                Dispatcher.Invoke(() =>
                {
                    btnConnect.Content = "断开";
                    btnConnect.Background = new SolidColorBrush(Color.FromRgb(220, 80, 80));
                    cmbPorts.IsEnabled = true;
                    cmbBaudRate.IsEnabled = true;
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
                cts?.Cancel();  // 取消数据接收任务
                updateTimer.Stop();// 停止界面更新定时器
                dataStopwatch.Stop();// 停止采样率计时器

                if (serialPort != null && serialPort.IsOpen)
                {
                    await Task.Delay(100);  // 等待数据接收任务结束
                    serialPort.Close();  // 关闭串口
                    serialPort.Dispose();  // 释放串口资源
                    serialPort = null;  // 清空串口实例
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
        #endregion
        #region 串口数据接收和处理
        /// <summary>
        /// 异步数据接收任务
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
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
                string cleanLine = line.Trim();// 去除首尾空白字符
                cleanLine = Regex.Replace(cleanLine, @"[^\x20-\x7E]", ""); // 移除非ASCII字符

                if (string.IsNullOrWhiteSpace(cleanLine)) return;
                //解析为双精度浮点数，使用TryParse避免异常
                if (double.TryParse(cleanLine, out double rawValue))
                {
                    DateTime currentTime = DateTime.Now;

                    lock (dataLock)
                    {
                        double elapsedSeconds = (currentTime - startTime).TotalSeconds;  // 计算原始数据的相对时间戳，存储到原始数据缓冲区
                        rawDataBuffer.Add(new DataPoint(elapsedSeconds, rawValue));
                        ProcessDownsample(rawValue, currentTime);// 降采样处理
                        totalDataPoints++; // 增加总数据点计数

                        sampleTimes.Enqueue(currentTime); // 记录采样时间戳，用于原始采样率计算
                        if (sampleTimes.Count > SampleWindow)
                        {
                            sampleTimes.Dequeue(); // 超出窗口大小，移除最旧的时间戳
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
        /// <summary>
        /// 原始采样率计算
        /// </summary>
        private void CalculateSamplingRate()
        {
            lock (dataLock)
            {
                //基于sampleTimes队列的时间戳间隔计算，准确性高，反映真实采样间隔；
                if (sampleTimes.Count >= 2)
                {
                    var times = sampleTimes.ToArray();
                    double totalSeconds = (times[times.Length - 1] - times[0]).TotalSeconds;

                    if (totalSeconds > 0)
                    {
                        currentSamplingRate = (sampleTimes.Count - 1) / totalSeconds;
                    }
                }
                //备选方法：基于数据点计数和时间间隔的采样率计算，简化计算但可能不够准确；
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
        #endregion

        /// <summary>
        /// 窗口关闭时清理资源
        /// </summary>
        /// <param name="e"></param>
        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);  // 调用基类方法
            cts?.Cancel();  // 取消数据接收任务
            serialPort?.Close(); // 关闭串口
            serialPort?.Dispose();  // 释放串口资源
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