using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZebraConsoleApp
{
    internal static class Program
    {
        private static readonly object SyncRoot = new object();
        private static readonly object LogSyncRoot = new object();
        private static readonly TimeSpan ScanWindow = TimeSpan.FromSeconds(10);

        private static CancellationTokenSource _scanCts;
        private static bool _scannerIsOn;
        private static string _logFilePath;

        private static readonly StringBuilder ScanBuffer = new StringBuilder();
        private static DateTime _lastScanCharTime = DateTime.MinValue;

        private static int Main(string[] args)
        {
            Console.Title = "Zebra ET60 Scanner Console";

            _logFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ZebraConsoleApp.log");

            WriteLine("App started.");
            WriteLine("Executable path: " + AppDomain.CurrentDomain.BaseDirectory);
            WriteLine("Log file path: " + _logFilePath);

            if (!CheckZBCtrlServiceIsRunning())
            {
                WriteLine("ZBCtrlServiceNamedPipe was not found.");
                WriteLine("Make sure Zebra Control Hub service is running.");
                WriteLine("Press Enter to exit.");
                Console.ReadLine();
                return 1;
            }

            WriteLine("ZBCtrlServiceNamedPipe found.");
            WriteLine("Press Space to start scanner for 10 seconds.");
            WriteLine("Press Esc to exit the app.");
            WriteLine("If scanner input is received while scan window is active, it will be logged and scanner will be stopped.");

            try
            {
                while (true)
                {
                    ConsoleKeyInfo key = Console.ReadKey(intercept: true);

                    bool scannerActive;
                    lock (SyncRoot)
                    {
                        scannerActive = _scannerIsOn;
                    }

                    if (scannerActive)
                    {
                        if (HandleScannerInput(key))
                        {
                            continue;
                        }
                    }

                    if (key.Key == ConsoleKey.Spacebar)
                    {
                        WriteLine("Space pressed.");
                        StartOrRestartScanWindow();
                    }
                    else if (key.Key == ConsoleKey.Escape)
                    {
                        WriteLine("Esc pressed.");
                        StopScanner("Exit requested");
                        WriteLine("App stopped.");
                        return 0;
                    }
                    else
                    {
                        WriteLine("Ignored key: " + key.Key);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Unhandled error: " + ex);
                StopScanner("Unhandled error cleanup");
                return 2;
            }
        }

        private static bool HandleScannerInput(ConsoleKeyInfo key)
        {
            DateTime now = DateTime.Now;

            lock (SyncRoot)
            {
                if (!_scannerIsOn)
                {
                    return false;
                }

                if (ScanBuffer.Length > 0 && (now - _lastScanCharTime) > TimeSpan.FromSeconds(2))
                {
                    WriteLine("Clearing stale scanner input buffer due to inactivity timeout.");
                    ScanBuffer.Clear();
                }

                _lastScanCharTime = now;

                if (key.Key == ConsoleKey.Enter)
                {
                    if (ScanBuffer.Length > 0)
                    {
                        string barcode = ScanBuffer.ToString();
                        ScanBuffer.Clear();

                        WriteLine("Scan detected. Barcode read: " + barcode);
                        WriteLine("Stopping scanner because a barcode was read.");
                        StopScanner("Barcode read");
                        return true;
                    }

                    return true;
                }

                char c = key.KeyChar;

                if (!char.IsControl(c))
                {
                    ScanBuffer.Append(c);
                    WriteLine("Scanner input char received: " + c);
                    return true;
                }

                return false;
            }
        }

        private static void StartOrRestartScanWindow()
        {
            CancellationTokenSource oldCts;
            CancellationTokenSource newCts = new CancellationTokenSource();

            lock (SyncRoot)
            {
                oldCts = _scanCts;
                _scanCts = newCts;
                ScanBuffer.Clear();
                _lastScanCharTime = DateTime.MinValue;
            }

            if (oldCts != null)
            {
                oldCts.Cancel();
                oldCts.Dispose();
                WriteLine("Existing scan window canceled because a new one was started.");
            }

            AsyncSetWmiBarcodeReader(true);

            Task.Run(() => RunScanWindowTimer(newCts));
        }

        private static async Task RunScanWindowTimer(CancellationTokenSource cts)
        {
            try
            {
                WriteLine("Scan window active for 10 seconds.");
                await Task.Delay(ScanWindow, cts.Token);

                lock (SyncRoot)
                {
                    if (!ReferenceEquals(_scanCts, cts))
                    {
                        return;
                    }

                    _scanCts = null;
                }

                WriteLine("10-second timer expired. Stopping scanner.");
                AsyncSetWmiBarcodeReader(false);
                cts.Dispose();
            }
            catch (TaskCanceledException)
            {
                WriteLine("Scan window timer canceled.");
            }
            catch (Exception ex)
            {
                WriteLine("Timer error: " + ex);
            }
        }

        private static void StopScanner(string reason)
        {
            CancellationTokenSource ctsToDispose;

            lock (SyncRoot)
            {
                ctsToDispose = _scanCts;
                _scanCts = null;
                ScanBuffer.Clear();
                _lastScanCharTime = DateTime.MinValue;
            }

            if (ctsToDispose != null)
            {
                ctsToDispose.Cancel();
                ctsToDispose.Dispose();
            }

            if (_scannerIsOn)
            {
                WriteLine("Stopping scanner. Reason: " + reason);
                AsyncSetWmiBarcodeReader(false);
            }
            else
            {
                WriteLine("Scanner already off. Reason: " + reason);
            }
        }

        private static void AsyncSetWmiBarcodeReader(bool turnOn)
        {
            try
            {
                Task.Run(() =>
                {
                    if (turnOn)
                    {
                        WriteLine("Preparing scanner start sequence: OFF -> short delay -> ON.");
                        SetWmiBarcodeReader(false);
                        SpinWait.SpinUntil(() => false, 100);
                        SetWmiBarcodeReader(true);

                        lock (SyncRoot)
                        {
                            _scannerIsOn = true;
                        }

                        WriteLine("Scanner started.");
                    }
                    else
                    {
                        SetWmiBarcodeReader(false);

                        lock (SyncRoot)
                        {
                            _scannerIsOn = false;
                        }

                        WriteLine("Scanner stopped.");
                    }
                });
            }
            catch (Exception ex)
            {
                WriteLine("AsyncSetWmiBarcodeReader exception: " + ex);
            }
        }

        private static void SetWmiBarcodeReader(bool turnOn)
        {
            try
            {
                byte type = 1;
                byte value = turnOn ? (byte)1 : (byte)0;

                string message = BuildTriggerBiosFunMessage(type, value);

                WriteLine("Sending command: " + (turnOn ? "ON" : "OFF"));
                string response = ConnectHost(message);

                if (response == "NA")
                {
                    WriteLine("Named pipe was not found.");
                }
                else if (response == "fail")
                {
                    WriteLine("Named pipe call returned fail.");
                }
                else if (string.IsNullOrWhiteSpace(response))
                {
                    WriteLine("Named pipe returned empty response.");
                }
                else
                {
                    WriteLine("Named pipe response: " + response);
                }
            }
            catch (Exception ex)
            {
                WriteLine("SetWmiBarcodeReader exception: " + ex);
            }
        }

        private static string BuildTriggerBiosFunMessage(byte arg0, byte arg1)
        {
            return "cmd:wmi;data:179,0,18,0,10,0,0,0," + arg0 + "," + arg1;
        }

        private static string ConnectHost(string message)
        {
            const string fullPipeName = @"\\.\pipe\ZBCtrlServiceNamedPipe";

            try
            {
                if (!Directory.GetFiles(@"\\.\pipe\").Contains(fullPipeName))
                {
                    WriteLine("Pipe check failed. " + fullPipeName + " was not found.");
                    return "NA";
                }
            }
            catch (Exception ex)
            {
                WriteLine("Pipe enumeration error: " + ex);
                return "fail";
            }

            NamedPipeClientStream pipe = new NamedPipeClientStream(".", "ZBCtrlServiceNamedPipe", PipeDirection.InOut);

            try
            {
                using (pipe)
                using (StreamReader reader = new StreamReader(pipe))
                using (StreamWriter writer = new StreamWriter(pipe))
                {
                    if (!pipe.IsConnected)
                    {
                        WriteLine("Connecting to named pipe...");
                        pipe.Connect(20000);
                        WriteLine("Connected to named pipe.");
                    }

                    WriteLine("Writing pipe message: " + message);
                    writer.Write(message);
                    writer.Flush();
                    WriteLine("Pipe message sent.");

                    WriteLine("Waiting for pipe drain...");
                    pipe.WaitForPipeDrain();
                    WriteLine("Pipe drain completed.");

                    WriteLine("Reading pipe response...");
                    string result = reader.ReadToEnd();
                    WriteLine("Read completed.");

                    if (string.IsNullOrEmpty(result))
                    {
                        WriteLine("Raw pipe response: <empty>");
                    }
                    else
                    {
                        WriteLine("Raw pipe response: " + result);
                    }

                    return result;
                }
            }
            catch (Exception ex)
            {
                WriteLine("ConnectHost exception: " + ex);
                return "fail";
            }
        }

        private static bool CheckZBCtrlServiceIsRunning()
        {
            try
            {
                return Directory.GetFiles(@"\\.\pipe\")
                    .Contains(@"\\.\pipe\ZBCtrlServiceNamedPipe");
            }
            catch (Exception ex)
            {
                WriteLine("CheckZBCtrlServiceIsRunning exception: " + ex);
                return false;
            }
        }

        private static void WriteLine(string message)
        {
            string stampedMessage = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;

            lock (LogSyncRoot)
            {
                Console.WriteLine(stampedMessage);

                try
                {
                    File.AppendAllText(_logFilePath, stampedMessage + Environment.NewLine);
                }
                catch
                {
                }
            }
        }
    }
}