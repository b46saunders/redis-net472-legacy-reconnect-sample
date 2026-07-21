# Redis Pub/Sub Reconnect Sample

This sample contains two .NET Framework 4.7.2 console apps using `StackExchange.Redis` version `2.2.4`.

Its main purposes is to inform us on a legacy app that is running in production as part of critical path infrastructure that has been identified as a single point of failure. This demo aims to understand the reconnect behaviours of the specific StackExechangeRedis client in use to help plan a route forward in implementation.

---

# Summary of findings

- With `StackExchange.Redis` pinned to `2.2.4`, the client detected a stopped Redis primary through `ConnectionFailed` events and later reported `ConnectionRestored` when the node returned.
- During a 60-second test where `redis1master` was stopped after 10 seconds and restored after 30 seconds, the producer continued publishing without observed publish exceptions because another configured primary remained available.
- The subscriber moved from `redis1master` to `redis2master` while `redis1master` was unavailable, then moved back to `redis1master` after it reconnected. This was confirmed using `ISubscriber.IdentifyEndpointAsync` in the message handler.
- Redis Pub/Sub is not durable. Messages can be missed during connection loss, endpoint switching, or resubscription windows even when the client reconnects successfully.
- This topology demonstrates client reconnect and endpoint switching behaviour only. It is not Redis Cluster, Sentinel, or an HA design for automatic primary election.
- For a critical-path production system, this behaviour reduces hard dependency on a single reachable Redis endpoint, but does not by itself remove the single point of failure at the messaging semantics level. A forward plan should separately address topology, failover ownership, message durability requirements, and operational monitoring.

Example topology:

```text
             +----------+                  +----------+
             | Producer |                  | Consumer |
             | C1       |                  | C2       |
             +----------+                  +----------+
                  |                             |
                  |                             |
                  +-------------+---------------+
                                |
                                |
          connection string contains all four Redis endpoints
                                |
              +------------------+------------------+---------------------+
              |                  |                  |                     |
              |                  |                  |                     |
       +---------------+    +---------------+    +---------------+    +---------------+
       | M1            |----| R1            |    | M2            |----| R2            |
       | redis1master  |    | redis1replica |    | redis2master  |    | redis2replica |
       | 6383          |    | 6380          |    | 6381          |    | 6382          |
       +---------------+    +---------------+    +---------------+    +---------------+

     M1/R1 and M2/R2 are independent Redis primary/replica pairs.
     There is no Sentinel, Redis Cluster, or automatic primary election.
```

Observed sequence:

```text
     C1 Producer        C2 Consumer        M1 redis1master        M2 redis2master
          |                  |                  |                      |
          |                  | subscribe test   |                      |
          |                  |----------------->|                      |
          | publish test     |                  |                      |
          |------------------------------------>|                      |
          |                  |<-----------------|                      |
          |                  | message via M1   |                      |
          |                  |                  |                      |
          |                  |                  X stopped at 10s       |
          |                  |                  |                      |
          | publish test     |                  |                      |
          |----------------------------------------------------------->|
          |                  | still subscribed via M1                 |
          |                  | message missed                          |
          |                  |                  |                      |
          |                  | detects M1 down                         |
          |                  | REDIS-CONNECTION-FAILED / ENDPOINT-DOWN |
          |                  |                  |                      |
          |                  | subscribe test via M2                   |
          |                  |---------------------------------------->|
          |                  |                  |                      |
          | publish test     |                  |                      |
          |----------------------------------------------------------->|
          |                  |<-----------------------------------------|
          |                  | message via M2 during M1 outage         |
          |                  |                  |                      |
          |                  |                  | restored at 30s      |
          |                  |                  |                      |
          |                  | subscription restored via M1            |
          |                  |----------------->|                      |
          | publish test     |                  |                      |
          |------------------------------------>|                      |
          |                  |<-----------------|                      |
          |                  | message via M1 after reconnect          |
          |                  |                  |                      |
```

Repro steps:

1. Start the Redis topology with `docker compose up -d`.
2. Build the .NET Framework 4.7.2 producer and consumer with `dotnet build .\RedisPubSubReconnect.sln`.
3. Run `.\run-redis1master-down-test.ps1`.
4. Observe the consumer log under `logs\`. During the outage, `subscribedEndpoint` changes from `localhost:6383` (`redis1master`) to `localhost:6381` (`redis2master`), then changes back after `redis1master` reconnects.


---


# Setup

- `Producer` publishes one message every 100 ms to channel `test`.
- `Consumer` subscribes to channel `test`.
- `docker-compose.yml` starts four Redis 6 containers: two primaries and one replica for each primary.

## Redis topology

| Service | Role | Container port | Host port |
| --- | --- | --- | --- |
| `redis1master` | Primary | `6379` | `6383` |
| `redis1replica` | Replica of `redis1master` | `6379` | `6380` |
| `redis2master` | Primary | `6379` | `6381` |
| `redis2replica` | Replica of `redis2master` | `6379` | `6382` |

## Connection string

Both apps use the same connection string:

```text
redis1master:6383,redis1replica:6380,redis2master:6381,redis2replica:6382,abortConnect=false,connectRetry=10,connectTimeout=5000,syncTimeout=5000,keepAlive=10
```

You can override it at runtime with the `REDIS_CONNECTION_STRING` environment variable.

Because the apps run on the Windows host, add these hostnames to your hosts file so they resolve to Docker Desktop:

```text
127.0.0.1 redis1master
127.0.0.1 redis1replica
127.0.0.1 redis2master
127.0.0.1 redis2replica
```

On Windows the hosts file is usually:

```text
C:\Windows\System32\drivers\etc\hosts
```

## Run

Start Redis:

```powershell
cd redis-pubsub-reconnect
docker compose up -d
```

Restore and build:

```powershell
dotnet restore .\RedisPubSubReconnect.sln
dotnet build .\RedisPubSubReconnect.sln
```

Run the consumer in one terminal:

```powershell
dotnet run --project .\Consumer\Consumer.csproj
```

Run the producer in another terminal:

```powershell
dotnet run --project .\Producer\Producer.csproj
```

Press Enter or Ctrl+C in either app to stop it.

To make either app stop automatically after a fixed number of seconds, pass `--run-for`:

```powershell
dotnet run --project .\Consumer\Consumer.csproj -- --run-for 60
dotnet run --project .\Producer\Producer.csproj -- --run-for 60
```

## Connection-change logging

Both apps write timestamped structured console events:

| Event | Meaning |
| --- | --- |
| `ENDPOINT-UP` | Initial endpoint ping succeeded. |
| `ENDPOINT-DOWN` | The per-endpoint monitor detected a Redis endpoint stopped responding. |
| `ENDPOINT-RESTORED` | The per-endpoint monitor detected a previously down endpoint responding again. |
| `REDIS-CONNECTION-FAILED` | StackExchange.Redis raised `ConnectionFailed`. |
| `REDIS-CONNECTION-RESTORED` | StackExchange.Redis raised `ConnectionRestored`. |
| `REDIS-CONFIGURATION-CHANGED` | StackExchange.Redis observed a configuration change. |
| `REDIS-ERROR` | StackExchange.Redis raised an error message. |
| `REDIS-INTERNAL-ERROR` | StackExchange.Redis raised an internal error. |
| `PUBLISH` | Producer published a message. |
| `PUBLISH-FAILED` | Producer publish failed. |
| `MESSAGE` | Consumer received a message. |

Run this 60-second scenario to capture what the producer and consumer detect when `redis1master` goes down at 10 seconds and comes back at 30 seconds:

```powershell
dotnet build .\RedisPubSubReconnect.sln
.\run-redis1master-down-test.ps1
```

The script writes timestamped producer and consumer logs under `redis-pubsub-reconnect\logs`.

By default the script starts both console apps with `--run-for 60`, stops `redis1master` after 10 seconds, starts it again 20 seconds later, and then lets both apps terminate themselves at 60 seconds.

## Notes

This is a pair of independent Redis primary/replica groups, not a Redis Cluster or Sentinel deployment. Redis Pub/Sub messages are delivered by the server handling the publish/subscribe operation; this setup is useful for observing StackExchange.Redis reconnect behavior across the configured endpoints, but it does not make Pub/Sub messages durable.
