using System;
using System.Configuration;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Producer
{
    internal static class Program
    {
        private const string ChannelName = "test";
        private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(100);

        private static async Task Main(string[] args)
        {
            var connectionString = Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING")
                ?? ConfigurationManager.AppSettings["RedisConnectionString"];
            var exit = new ManualResetEventSlim(false);

            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                eventArgs.Cancel = true;
                exit.Set();
            };

            StartAutoExitTimer(exit, args);

            Console.WriteLine("Producer starting.");
            Console.WriteLine("Publishing to channel '{0}' every 100 ms.", ChannelName);
            Log("INFO", "Redis connection string: {0}", connectionString);
            Console.WriteLine("Press Enter or Ctrl+C to exit.");

            var options = ConfigurationOptions.Parse(connectionString);

            using (var redis = await ConnectionMultiplexer.ConnectAsync(options))
            {
                WireConnectionEvents(redis);
                StartEndpointMonitor(redis, options, exit);

                var subscriber = redis.GetSubscriber();
                var sequence = 0L;

                if (!Console.IsInputRedirected)
                {
                    Thread inputThread = new Thread(() =>
                    {
                        Console.ReadLine();
                        exit.Set();
                    });
                    inputThread.IsBackground = true;
                    inputThread.Start();
                }

                while (!exit.IsSet)
                {
                    sequence++;
                    var payload = string.Format(
                        "message {0} from producer at {1:O}",
                        sequence,
                        DateTimeOffset.UtcNow);

                    try
                    {
                        await subscriber.PublishAsync(ChannelName, payload);
                        Log("PUBLISH", "{0}", payload);
                    }
                    catch (RedisException ex)
                    {
                        Log("PUBLISH-FAILED", "{0}", ex.Message);
                    }

                    if (!exit.IsSet)
                    {
                        await Task.Delay(PublishInterval);
                    }
                }
            }

            Console.WriteLine("Producer stopped.");
        }

        private static void WireConnectionEvents(ConnectionMultiplexer redis)
        {
            redis.ConnectionFailed += (sender, args) =>
                Log("REDIS-CONNECTION-FAILED", "endpoint={0}; connectionType={1}; failureType={2}; exception={3}",
                    args.EndPoint,
                    args.ConnectionType,
                    args.FailureType,
                    args.Exception != null ? args.Exception.Message : string.Empty);

            redis.ConnectionRestored += (sender, args) =>
                Log("REDIS-CONNECTION-RESTORED", "endpoint={0}; connectionType={1}; failureType={2}",
                    args.EndPoint,
                    args.ConnectionType,
                    args.FailureType);

            redis.ErrorMessage += (sender, args) =>
                Log("REDIS-ERROR", "endpoint={0}; message={1}", args.EndPoint, args.Message);

            redis.ConfigurationChanged += (sender, args) =>
                Log("REDIS-CONFIGURATION-CHANGED", "endpoint={0}", args.EndPoint);

            redis.ConfigurationChangedBroadcast += (sender, args) =>
                Log("REDIS-CONFIGURATION-BROADCAST", "endpoint={0}", args.EndPoint);

            redis.InternalError += (sender, args) =>
                Log("REDIS-INTERNAL-ERROR", "endpoint={0}; origin={1}; exception={2}",
                    args.EndPoint,
                    args.Origin,
                    args.Exception != null ? args.Exception.Message : string.Empty);
        }

        private static void StartEndpointMonitor(ConnectionMultiplexer redis, ConfigurationOptions options, ManualResetEventSlim exit)
        {
            Task.Run(async () =>
            {
                var endpoints = options.EndPoints.Cast<EndPoint>().ToArray();
                var endpointIsUp = endpoints.ToDictionary(endpoint => endpoint, endpoint => (bool?)null);

                while (!exit.IsSet)
                {
                    foreach (var endpoint in endpoints)
                    {
                        var isUp = await PingEndpointAsync(redis, endpoint);
                        var previous = endpointIsUp[endpoint];

                        if (!previous.HasValue)
                        {
                            Log(isUp ? "ENDPOINT-UP" : "ENDPOINT-DOWN", "endpoint={0}", endpoint);
                        }
                        else if (previous.Value && !isUp)
                        {
                            Log("ENDPOINT-DOWN", "endpoint={0}", endpoint);
                        }
                        else if (!previous.Value && isUp)
                        {
                            Log("ENDPOINT-RESTORED", "endpoint={0}", endpoint);
                        }

                        endpointIsUp[endpoint] = isUp;
                    }

                    if (!exit.IsSet)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1));
                    }
                }
            });
        }

        private static async Task<bool> PingEndpointAsync(ConnectionMultiplexer redis, EndPoint endpoint)
        {
            try
            {
                var server = redis.GetServer(endpoint);
                await server.PingAsync();
                return true;
            }
            catch (RedisException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static void Log(string eventName, string message, params object[] args)
        {
            Console.WriteLine("[{0:O}] [{1}] {2}", DateTimeOffset.UtcNow, eventName, string.Format(message, args));
        }

        private static void StartAutoExitTimer(ManualResetEventSlim exit, string[] args)
        {
            var runSeconds = GetRunSeconds(args);
            if (!runSeconds.HasValue)
            {
                return;
            }

            Thread timerThread = new Thread(() =>
            {
                Log("INFO", "Auto-exit enabled; process will stop after {0} seconds.", runSeconds.Value);
                exit.Wait(TimeSpan.FromSeconds(runSeconds.Value));
                exit.Set();
            });

            timerThread.IsBackground = true;
            timerThread.Start();
        }

        private static int? GetRunSeconds(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--run-for", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(args[i], "--run-seconds", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException("Missing value for " + args[i]);
                    }

                    return ParsePositiveSeconds(args[i + 1], args[i]);
                }
            }

            var runSecondsValue = Environment.GetEnvironmentVariable("RUN_SECONDS");
            if (string.IsNullOrWhiteSpace(runSecondsValue))
            {
                return null;
            }

            return ParsePositiveSeconds(runSecondsValue, "RUN_SECONDS");
        }

        private static int ParsePositiveSeconds(string value, string name)
        {
            int runSeconds;
            if (!int.TryParse(value, out runSeconds) || runSeconds <= 0)
            {
                throw new ArgumentException(name + " must be a positive integer number of seconds.");
            }

            return runSeconds;
        }
    }
}
