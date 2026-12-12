# Messaging.RabbitMq

First broker adapter behind the transport port (`Messaging/Transport/`). Publishes to a topic exchange and consumes a
queue with **native DLX/DLQ**; reuses the shared `EventProcessingPipeline` (dedupe → resilience → dispatch → settle),
`IEventHandler<T>`, `IInboxProcessor`, sagas — nothing handler-side changes vs the in-memory transport.

> Compile-verified; **not yet runtime-verified** against a live broker. RabbitMQ.Client 7.x (async API).

## Wire-up

```csharp
builder.Services.AddRabbitMqEventBus(o =>
{
    o.ConnectionString = "amqp://guest:guest@localhost:5672/";
    o.Exchange = "wod.events";      // topic
    o.Queue    = "orders-service"; // this service's queue
}, typeof(Program).Assembly);      // scans for IEventHandler<T>

// same handler contract as in-memory:
public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> ctx, CancellationToken ct) { /* … */ }
}
```

## Topology (declared on start)

```
publish → exchange "wod.events" (topic, routing key = destination)
                     │  bind "#"
                     ▼
              queue "{Queue}"  ──(x-dead-letter-exchange)──► "wod.events.dlx" (fanout) ──► "wod.events.dlq"
```
- **Publish**: `TransportEventBus` → `RabbitMqSendTransport` → `BasicPublishAsync` (JSON body, `wod-event-type` header = assembly-qualified type, `traceparent` propagated, `Persistent` = `Durable`).
- **Consume**: `RabbitMqReceiveTransport` (prefetch, manual ack) → reconstruct envelope → `EventProcessingPipeline`.
- **Ack / DLQ**: pipeline → `ctx.AcknowledgeAsync` = `BasicAck`; `ctx.DeadLetterAsync` (retries exhausted) publishes the message to the **dead-letter exchange → DLQ** with the death headers `wod-dl-reason` and `wod-dl-exception-type` (publisher-confirmed on the consume channel), then acks it; if the publish is not confirmed it falls back to `BasicNack(requeue:false)` and the queue's native DLX moves it without the reason. An unparseable message takes the same path with reason `unparseable`. A message with no `message-id` gets a deterministic id (a hash of exchange, routing key, correlation id, timestamp and body), so a redelivery dedupes — set `message-id` on producers, since identical id-less messages collapse into one.

## Publish semantics

- **`mandatory: false`.** A publisher confirm attests that the broker accepted the message, not that a queue was bound
  to receive it. Publishing before a consumer has declared its queue is normal, so an unroutable message is discarded
  instead of failing the publish.
- **No retry wraps the publish.** A republish after an ambiguous failure duplicates the message, so the idempotency
  decision stays with the caller.

## Capabilities

`RabbitMqCapabilities`: `NativeDeadLetter = true` · `NativeDelay/NativeDedupe/NativeOrdering = false` (delay/dedupe emulated by the SDK where needed; single-queue only).

## Types

| Type | Role |
|---|---|
| `RabbitMqOptions` | connection · exchange · queue · DLX/DLQ · prefetch |
| `RabbitMqConnection` | lazy shared `IConnection` (singleton) |
| `RabbitMqSendTransport` | `ISendTransport` — publish to the topic exchange |
| `RabbitMqReceiveTransport` | `IReceiveTransport` — declare topology + consume → pipeline |
| `RabbitMqReceiveContext` | `ReceiveContext` — ack / publish-to-DLX with death headers + ack |
| `AddRabbitMqEventBus(…)` | DI registration |

## NEXT

- **Runtime verify** against a Testcontainers RabbitMQ (publish → consume → DLQ round-trip).
- Per-event-type routing/binding (currently binds `#` = all); consumer-group semantics; connection-recovery tuning.

## See also

- Port: [`../Transport/ISendTransport.cs`](../Transport/ISendTransport.cs) · [`IReceiveTransport.cs`](../Transport/IReceiveTransport.cs) · pipeline: [`../Transport/EventProcessingPipeline.cs`](../Transport/EventProcessingPipeline.cs)
- [`../Messaging.md`](../Messaging.md) · analysis: [`messaging-architecture-investigation.md`](../../../../../research/messaging/messaging-architecture-investigation.md)
