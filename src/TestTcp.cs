using System.Diagnostics;
using EasyTestSocket.Buf;
using EasyTestSocket.Network;

namespace EasyTestSocket;

public class TestTcp
{
    public string Host { get; set; }
    public int Port { get; set; }
    public string InputFormat { get; set; }
    public string OutputFormat { get; set; }
    public string Input { get; set; }
    public int Timeout { get; set; }
    public int MaxConnections { get; set; }
    public TimeSpan Duration { get; set; }

    public CancellationTokenSource StopTokenSource { get; }

    private readonly PackFormatter _inputFormatter;
    private readonly PackFormatter? _outputFormatter;
    private readonly SocketFactory _socketFactory;
    private readonly CancellationToken _token;

    private readonly List<TestSocket> _testSockets;
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _workersDoneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _benchStartTimestamp;
    private long _benchEndTimestamp;
    private Exception? _error;

    public TestTcp(string host, int port, string inputFormat = ">ni32s4s",
                   string outputFormat = ">ii32s16s",
                   string input = "0,helloworld,name",
                   int outputMode = 0,
                   int timeout = 2000,
                   int maxConnections = 200,
                   int duration = 10000)
    {
        Host = host;
        Port = port;
        InputFormat = inputFormat;
        OutputFormat = outputFormat;
        Input = input;
        Timeout = timeout;
        MaxConnections = maxConnections;
        Duration = TimeSpan.FromMilliseconds(duration);
        StopTokenSource = new CancellationTokenSource();

        _token = StopTokenSource.Token;
        _inputFormatter = new PackFormatter(inputFormat);
        if (outputMode == 1)
        {
            _outputFormatter = new PackFormatter(outputFormat);
        }
        _testSockets = new List<TestSocket>(maxConnections);

        _socketFactory = new SocketFactory(new SocketOption
        {
            ConnectTimeout = timeout,
            ReadTimeout = timeout,
            SendTimeout = timeout,
        });
    }

    public async Task StartAsync()
    {
        try
        {
            // 先真正异步并发建立全部 TCP 连接（不阻塞 ThreadPool 线程，避免建连饿死 DoReceive），
            // 全部就绪后再开始压测计时
            var connectTasks = new Task<TestSocket?>[MaxConnections];
            for (var i = 0; i < MaxConnections; i++)
            {
                var buf = _inputFormatter.Format(Input);
                var socket = new TestSocket(Host, Port, _socketFactory, _token, buf, Timeout, _outputFormatter?.Length ?? -1);
                connectTasks[i] = ConnectSocketAsync(socket);
            }

            var created = await Task.WhenAll(connectTasks);
            foreach (var s in created)
            {
                if (s != null)
                {
                    _testSockets.Add(s);
                }
            }

            // 全部就绪后统一记录起始时间并唤醒计时/进度打印线程
            Volatile.Write(ref _benchStartTimestamp, Stopwatch.GetTimestamp());
            _readyTcs.TrySetResult();

            // 单一后台超时扫描器，替代每请求 WaitAsync 争用客户端全局 TimerQueue 锁
            using var sweeperCts = new CancellationTokenSource();
            var sweeperTask = RunTimeoutSweeperAsync(sweeperCts.Token);

            var testTasks = new List<Task>(_testSockets.Count);
            foreach (var client in _testSockets)
            {
                testTasks.Add(client.StartBenchmark());
            }

            await Task.WhenAll(testTasks);
            Volatile.Write(ref _benchEndTimestamp, Stopwatch.GetTimestamp());

            await sweeperCts.CancelAsync();
            try
            {
                await sweeperTask;
            }
            catch (OperationCanceledException)
            {
                // expected
            }
        }
        finally
        {
            _readyTcs.TrySetResult();
            _workersDoneTcs.TrySetResult();
        }
    }

    private async Task<TestSocket?> ConnectSocketAsync(TestSocket socket)
    {
        try
        {
            await socket.ConnectAsync();
            return socket;
        }
        catch (Exception e)
        {
            _error = e;
            return null;
        }
    }

    private async Task RunTimeoutSweeperAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var now = Stopwatch.GetTimestamp();
            for (var i = 0; i < _testSockets.Count; i++)
            {
                _testSockets[i].CheckTimeout(now);
            }
        }
    }

    public async Task PrintAsync()
    {
        Console.WriteLine($"Test {Host}:{Port} with {MaxConnections} connections for {Duration.TotalSeconds} seconds.");
        await _readyTcs.Task;

        var totalSeconds = Math.Max(1, (int)Math.Ceiling(Duration.TotalSeconds));
        var interactive = !Console.IsOutputRedirected;
        var width = interactive ? Math.Max(1, (int)Math.Ceiling(Console.BufferWidth * 0.5 / totalSeconds)) : 4;
        var currTop = interactive ? Console.CursorTop : 0;

        var perSecondQps = new List<long>(totalSeconds);
        long lastSuccess = 0;
        var seconds = 0;

        while (seconds < totalSeconds)
        {
            await Task.Delay(1000);
            seconds++;

            if (interactive)
            {
                Console.SetCursorPosition(0, currTop);
                Console.Write('[');
                Console.Write(new string('=', width * seconds));
                Console.Write(new string(' ', width * (totalSeconds - seconds)));
                Console.Write(']');
                Console.Write(" {0}s", seconds);
            }

            long currentSuccess = 0;
            for (var i = 0; i < _testSockets.Count; i++)
            {
                currentSuccess += _testSockets[i].Result.ReadSuccess();
            }
            perSecondQps.Add(currentSuccess - lastSuccess);
            lastSuccess = currentSuccess;
        }

        await StopTokenSource.CancelAsync();
        await _workersDoneTcs.Task;

        if (interactive)
        {
            Console.WriteLine();
        }
        Console.WriteLine("Done!");

        long total = 0;
        long success = 0;
        long failed = 0;
        long timeout = 0;
        long error = 0;
        long totalTxBytes = 0;
        long totalRxBytes = 0;

        var minLatency = long.MaxValue;
        long maxLatency = 0;
        long latencyCount = 0;
        double latencySum = 0;
        double latencySumSq = 0;
        var mergedHistogram = new LatencyHistogram();

        foreach (var socket in _testSockets)
        {
            var r = socket.Result;
            total += r.Total;
            success += r.Success;
            failed += r.Failed;
            timeout += r.Timeout;
            error += r.Error;
            totalTxBytes += r.TxBytes;
            totalRxBytes += r.RxBytes;

            if (r.LatencyCount > 0)
            {
                if (r.Min < minLatency) minLatency = r.Min;
                if (r.Max > maxLatency) maxLatency = r.Max;
                latencyCount += r.LatencyCount;
                latencySum += r.SumElapsedUs;
                latencySumSq += r.SumSqElapsedUs;
                mergedHistogram.MergeFrom(r.Histogram);
            }
        }

        if (latencyCount == 0)
        {
            minLatency = 0;
        }

        var startTs = Volatile.Read(ref _benchStartTimestamp);
        var endTs = Volatile.Read(ref _benchEndTimestamp);
        var elapsedSec = startTs > 0 && endTs > startTs
            ? Stopwatch.GetElapsedTime(startTs, endTs).TotalSeconds
            : Duration.TotalSeconds;
        if (elapsedSec <= 0)
        {
            elapsedSec = Duration.TotalSeconds;
        }

        var minTps = perSecondQps.Count > 0 ? perSecondQps.Min() : 0;
        var maxTps = perSecondQps.Count > 0 ? perSecondQps.Max() : 0;
        var avgTps = success / elapsedSec;
        var stdDevTps = perSecondQps.Count > 0
            ? Math.Sqrt(perSecondQps.Select(x => Math.Pow(x - avgTps, 2)).Sum() / perSecondQps.Count)
            : 0;

        var avgLatency = latencyCount > 0 ? latencySum / latencyCount : 0;
        var variance = latencyCount > 0 ? Math.Max(0, latencySumSq / latencyCount - avgLatency * avgLatency) : 0;
        var stdDevLatency = Math.Sqrt(variance);
        var p50 = latencyCount > 0 ? mergedHistogram.GetPercentileUs(0.50) : 0;
        var p95 = latencyCount > 0 ? mergedHistogram.GetPercentileUs(0.95) : 0;
        var p99 = latencyCount > 0 ? mergedHistogram.GetPercentileUs(0.99) : 0;

        Console.Write("{0,-20}", "Statistics");
        Console.Write("{0,-15}", "Min");
        Console.Write("{0,-15}", "Avg");
        Console.Write("{0,-15}", "Max");
        Console.Write("{0,-15}", "Stdev");
        Console.WriteLine();

        Console.Write("{0,-20}", "Reqs/sec");
        Console.Write("{0,-15}", minTps);
        Console.Write("{0,-15:f2}", avgTps);
        Console.Write("{0,-15}", maxTps);
        Console.Write("{0,-15:f2}", stdDevTps);
        Console.WriteLine();

        Console.Write("{0,-20}", "Latency");
        Console.Write("{0,-15}", FormatElapsedTime(minLatency));
        Console.Write("{0,-15}", FormatElapsedTime(avgLatency));
        Console.Write("{0,-15}", FormatElapsedTime(maxLatency));
        Console.Write("{0,-15}", FormatElapsedTime(stdDevLatency));
        Console.WriteLine();

        Console.WriteLine($"Latency Dist: P50={FormatElapsedTime(p50)}, P95={FormatElapsedTime(p95)}, P99={FormatElapsedTime(p99)}");
        Console.WriteLine();
        Console.WriteLine($"Total: {total}, Success: {success}, Failed: {failed}, Timeout: {timeout}, Error: {error}");
        Console.WriteLine($"Throughput: Total {FormatSize((totalTxBytes + totalRxBytes) / elapsedSec)}/s (Tx {FormatSize(totalTxBytes / elapsedSec)}/s, Rx {FormatSize(totalRxBytes / elapsedSec)}/s)");

        if (_error != null)
        {
            Console.WriteLine($"Exception: {_error.Message}");
            Console.WriteLine(_error);
        }
        else
        {
            var ex = _testSockets.FirstOrDefault(s => s.Error != null)?.Error;
            if (ex != null)
            {
                Console.WriteLine($"Exception: {ex.Message}");
                Console.WriteLine(ex);
            }
        }
    }

    public static string FormatElapsedTime(double elapsedUs)
    {
        if (elapsedUs >= 1000)
        {
            return $"{elapsedUs / 1000.0:f2}ms";
        }

        return $"{elapsedUs:f1}us";
    }

    public static string FormatSize(double size)
    {
        return size switch
        {
            > 1024 * 1024 => $"{size / 1024.0 / 1024.0:f2}MB",
            > 1024 => $"{size / 1024.0:f2}KB",
            _ => $"{size:f0}B"
        };
    }
}

/// <summary>
/// 零分配分段直方图（微秒精度），用于精准汇总 P50 / P95 / P99 延迟分布
/// </summary>
public sealed class LatencyHistogram
{
    // 0..10ms 按 10us 分桶（1000 桶）；10ms..100ms 按 100us 分桶（900 桶）；100ms..10s 按 10ms 分桶（990 桶）；>=10s 溢出桶（1 桶）
    private const int FineLimitUs = 10_000;
    private const int FineBuckets = 1000;
    private const int MidLimitUs = 100_000;
    private const int MidBuckets = 900;
    private const int CoarseLimitUs = 10_000_000;
    private const int CoarseBuckets = 990;
    private const int TotalBuckets = FineBuckets + MidBuckets + CoarseBuckets + 1;

    private readonly long[] _buckets = new long[TotalBuckets];
    private long _count;

    public void Record(long elapsedUs)
    {
        if (elapsedUs < 0) elapsedUs = 0;
        int idx;
        if (elapsedUs < FineLimitUs)
        {
            idx = (int)(elapsedUs / 10);
        }
        else if (elapsedUs < MidLimitUs)
        {
            idx = FineBuckets + (int)((elapsedUs - FineLimitUs) / 100);
        }
        else if (elapsedUs < CoarseLimitUs)
        {
            idx = FineBuckets + MidBuckets + (int)((elapsedUs - MidLimitUs) / 10_000);
        }
        else
        {
            idx = TotalBuckets - 1;
        }

        _buckets[idx]++;
        _count++;
    }

    public void MergeFrom(LatencyHistogram other)
    {
        for (var i = 0; i < TotalBuckets; i++)
        {
            _buckets[i] += other._buckets[i];
        }
        _count += other._count;
    }

    public double GetPercentileUs(double percentile)
    {
        if (_count == 0) return 0;
        var target = (long)Math.Ceiling(_count * percentile);
        if (target < 1) target = 1;

        long acc = 0;
        for (var i = 0; i < TotalBuckets; i++)
        {
            acc += _buckets[i];
            if (acc >= target)
            {
                if (i < FineBuckets) return (i + 1) * 10.0;
                if (i < FineBuckets + MidBuckets) return FineLimitUs + (i - FineBuckets + 1) * 100.0;
                if (i < TotalBuckets - 1) return MidLimitUs + (i - FineBuckets - MidBuckets + 1) * 10_000.0;
                return CoarseLimitUs;
            }
        }
        return CoarseLimitUs;
    }
}

public sealed class BenchmarkResult
{
    private long _success;

    public long Total { get; private set; }
    public long Success => _success;
    public long Failed { get; private set; }
    public long Timeout { get; private set; }
    public long Error { get; set; }
    public long Min { get; private set; } = long.MaxValue;
    public long Max { get; private set; }
    public long LatencyCount { get; private set; }
    public double SumElapsedUs { get; private set; }
    public double SumSqElapsedUs { get; private set; }
    public long TxBytes { get; private set; }
    public long RxBytes { get; private set; }
    public LatencyHistogram Histogram { get; } = new();

    private long _start;

    public long ReadSuccess() => Volatile.Read(ref _success);

    public void StartRequest(int txLength)
    {
        Total++;
        TxBytes += txLength;
        _start = Stopwatch.GetTimestamp();
    }

    public void EndRequest(bool succeeded, bool timedOut, int rxLength)
    {
        var elapsedUs = (long)Stopwatch.GetElapsedTime(_start).TotalMicroseconds;
        if (elapsedUs < 0) elapsedUs = 0;

        LatencyCount++;
        SumElapsedUs += elapsedUs;
        SumSqElapsedUs += (double)elapsedUs * elapsedUs;
        Histogram.Record(elapsedUs);
        if (elapsedUs < Min) Min = elapsedUs;
        if (elapsedUs > Max) Max = elapsedUs;

        if (succeeded)
        {
            Volatile.Write(ref _success, _success + 1);
            RxBytes += rxLength;
        }
        else if (timedOut)
        {
            Timeout++;
        }
        else
        {
            Failed++;
        }
    }
}

public class TestSocket : MessageDecoder
{
    public BenchmarkResult Result { get; }

    private volatile SocketChannel _channel;
    private readonly string _host;
    private readonly int _port;
    private readonly SocketFactory _factory;
    private readonly CancellationToken _token;
    private readonly ByteBuf _buf;
    private readonly int _outputLength;
    private readonly long _timeoutTicks;
    private volatile TaskCompletionSource<int>? _tcs;
    private long _deadlineTicks;
    private SocketEventCode _connEventCode;
    public Exception? Error { get; set; }

    public TestSocket(string host, int port, SocketFactory factory, CancellationToken token, ByteBuf buf, int timeout, int size)
    {
        Result = new BenchmarkResult();
        _host = host;
        _port = port;
        _factory = factory;
        _token = token;
        _outputLength = size;
        _buf = buf;
        _timeoutTicks = (long)(timeout * (Stopwatch.Frequency / 1000.0));
        _channel = factory.Create(host, port, this);
    }

    public async Task<SocketEventCode> ConnectAsync()
    {
        try
        {
            _connEventCode = await _channel.ConnectAsync();
            return _connEventCode;
        }
        catch (Exception e)
        {
            Error = e;
            _connEventCode = SocketEventCode.ConnectFail;
            return _connEventCode;
        }
    }

    public void CheckTimeout(long nowTicks)
    {
        var deadline = Volatile.Read(ref _deadlineTicks);
        if (deadline != 0 && nowTicks >= deadline)
        {
            var pending = _tcs;
            if (pending != null && Volatile.Read(ref _deadlineTicks) == deadline)
            {
                pending.TrySetCanceled();
            }
        }
    }

    public async Task StartBenchmark()
    {
        if (_connEventCode != SocketEventCode.ConnectSucc)
        {
            return;
        }

        try
        {
            while (!_token.IsCancellationRequested && Error == null)
            {
                var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _tcs = tcs;
                Volatile.Write(ref _deadlineTicks, Stopwatch.GetTimestamp() + _timeoutTicks);

                _buf.Retain();
                Result.StartRequest(_buf.ReadableBytes);
                try
                {
                    var sent = await _channel.SendAsync(_buf);
                    if (!sent)
                    {
                        Volatile.Write(ref _deadlineTicks, 0);
                        _tcs = null;
                        Result.Error++;
                        if (!await TryReconnectAsync()) break;
                        continue;
                    }
                }
                catch (Exception e)
                {
                    Volatile.Write(ref _deadlineTicks, 0);
                    _tcs = null;
                    Error = e;
                    Result.Error++;
                    break;
                }

                var succeeded = false;
                var timedOut = false;
                var rxLen = 0;
                try
                {
                    rxLen = await tcs.Task;
                    succeeded = true;
                }
                catch (TaskCanceledException)
                {
                    timedOut = true;
                }
                catch (Exception e)
                {
                    Error = e;
                }
                finally
                {
                    Volatile.Write(ref _deadlineTicks, 0);
                    _tcs = null;
                }

                Result.EndRequest(succeeded, timedOut, rxLen);

                // 超时后重建连接，防止迟到回包错位污染下一条请求
                if (timedOut && !_token.IsCancellationRequested)
                {
                    if (!await TryReconnectAsync())
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            _channel.Close();
        }
    }

    private async Task<bool> TryReconnectAsync()
    {
        try
        {
            _channel.Close();
            ResetCumulation();
            _channel = _factory.Create(_host, _port, this);
            _connEventCode = await _channel.ConnectAsync();
            return _connEventCode == SocketEventCode.ConnectSucc;
        }
        catch (Exception e)
        {
            Error = e;
            return false;
        }
    }

    public override void OnEvent(SocketChannel channel, SocketEventCode eventCode, string content = "")
    {
        if (eventCode == SocketEventCode.Close && ReferenceEquals(channel, _channel))
        {
            _tcs?.TrySetException(new IOException("Connection closed by remote peer."));
        }
    }

    protected override void Decode(SocketChannel channel, ByteBuf buf)
    {
        if (!ReferenceEquals(channel, _channel))
        {
            buf.SkipBytes(buf.ReadableBytes);
            return;
        }

        if (_outputLength == -1)
        {
            // 默认读取 dataLen(4)
            if (buf.ReadableBytes >= 4)
            {
                var bodyLen = buf.GetInt();
                if (bodyLen < 0)
                {
                    buf.SkipBytes(buf.ReadableBytes);
                    _tcs?.TrySetException(new InvalidDataException($"Invalid negative dataLen: {bodyLen}"));
                    return;
                }

                var frameLen = bodyLen + 4;
                if (buf.ReadableBytes >= frameLen)
                {
                    buf.SkipBytes(frameLen);
                    _tcs?.TrySetResult(frameLen);
                }
            }
        }
        else
        {
            if (buf.ReadableBytes >= _outputLength)
            {
                buf.SkipBytes(_outputLength);
                _tcs?.TrySetResult(_outputLength);
            }
        }
    }
}
