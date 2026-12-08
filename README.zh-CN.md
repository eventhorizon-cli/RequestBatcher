# RequestBatcher

[![RequestBatcher](https://img.shields.io/nuget/v/RequestBatcher.svg?label=RequestBatcher)](https://www.nuget.org/packages/RequestBatcher)
[![RequestBatcher.OpenTelemetry](https://img.shields.io/nuget/v/RequestBatcher.OpenTelemetry.svg?label=RequestBatcher.OpenTelemetry)](https://www.nuget.org/packages/RequestBatcher.OpenTelemetry)
[![Build](https://github.com/eventhorizon-cli/RequestBatcher/actions/workflows/dotnet-build.yml/badge.svg)](https://github.com/eventhorizon-cli/RequestBatcher/actions/workflows/dotnet-build.yml)
[![Codecov](https://codecov.io/gh/eventhorizon-cli/RequestBatcher/graph/badge.svg)](https://codecov.io/gh/eventhorizon-cli/RequestBatcher)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[English](README.md) | **简体中文**

RequestBatcher 是一个运行在进程内的 .NET 批处理库，**原生支持单请求和批量请求**。调用方通过
`ExecuteAsync(request)` 提交单个请求，或通过 `ExecuteAsync(requests)` 提交一批请求，并等待对应结果。

RequestBatcher 会合并已经排队的请求，限制 Handler 批次并发数和队列容量，再将批次交给应用的 Handler 处理。
它适用于支持一次处理多个数据项的数据库、缓存和下游 API。

**它不会为了凑满 `BatchSize` 额外等待，也没有固定的收集窗口。** 执行名额全部占用时，新请求仍需排队。

![请求合并示意图](docs/assets/request-batcher-request-coalescing.zh-CN.svg)

多个独立的并发请求可以先合并为一个批次，再执行一次下游批量操作。图示仅用于说明：只有已经在同一 Partition 中排队的请求
才可能合并为同一批。

**一次批量 API 调用，不等于一次 Handler 调用。** 下图中，A、B 各调用一次批量 API，分别提交商品
`[101, 102, 103]` 和 `[102, 103, 104]` 的查询请求。图示展示可选的 Partition Key 路由，
相同商品 ID 的请求会进入同一个 Partition。

![显式批量拆分与 Handler 去重示意图](docs/assets/request-batcher-explicit-batch-merging.zh-CN.svg)

请求按 `ProductId` 逐项路由。图中，101、103 进入一个 Partition，102、104 进入另一个；来自 A、B 的请求
在各 Partition 中合并成 Handler 批次。

**去重由 Handler 在当前批次内完成。** 两个 Handler 批次分别查询 `[101, 103]` 和 `[102, 104]`，再按
`ProductId` 为各自批次中的请求回填结果：本例共查询 4 个商品，6 个请求各自得到结果。

这只是可能的分批结果。实际批次受入队时机、`BatchSize` 和调度影响；相同 Key 不保证进入同一批次，
不同批次也可能并发执行。
默认使用单个 Partition。当请求量很大且重复请求比例很高时，可以考虑按 Key 配置多个 Partition，
让相同 Key 的请求集中路由，再由 Handler 在每个批次内去重。多 Partition 也可能拆散批次，
应结合实际负载比较批次大小、下游调用量和延迟。

## 请求如何合并：机会式合并

![机会式合并动画](docs/assets/request-batcher-conveyor.zh-CN.svg)

图中展示单个 Partition、`MaxConcurrency=2` 和 `BatchSize=4`。跟着请求到达的顺序看：

1. **第一个请求 01 到达。** 队列里只有这一个请求，但有空闲的执行名额，所以调度循环立即取走它，交给 Handler，不等后面的请求。
2. **第二个请求 02 到达。** 01 还在执行，但另一个名额空着，所以 02 也立即被取走，单独组成一批。此时两个执行名额都被占用。
3. **03–05 到达，随后 06–08 到达。** 两个名额都还没释放，这 6 个请求只能留在队列里。这里是在等执行名额，不是在等凑满一批。
4. **01 完成，释放一个名额。** 调度循环从队列头取走最多 4 个请求，也就是 03–06，一起交给 Handler。07–08 继续排队。
5. **02 完成，另一个名额释放。** 队列里只剩 07–08，调度循环立即取走这 2 个，不会再等另外 2 个来凑满。

后开始的 07–08 比 03–06 更早完成，批次不保证按分派顺序完成。8 个请求通过 4 次 Handler 调用各自得到结果，批次大小依次为 1、1、4、2。
`BatchSize` 是单批上限，不是需要等待凑满的目标。动画每轮 15 秒，时间仅作示意。
[打开动画源码](docs/animations/opportunistic-merging/)；下载后打开 `index.html`，可以暂停并拖动动画。

RequestBatcher 基于 [BufferQueue](https://github.com/eventhorizon-cli/BufferQueue)，将 .NET 进程内已经排队的并发请求
合并为批次，交给应用的 Handler 处理。当前依赖 [BufferQueue 2.1.0](https://www.nuget.org/packages/BufferQueue/2.1.0)，
应用无需单独注册或配置它。

RequestBatcher 通过 `MaxConcurrency` 限制 Handler 批次并发，消费循环负责拉取和分发。详见[内部调度设计](docs/batch-dispatch-redesign.zh-CN.md#队列拓扑)。

这种批次处理可以理解为**机会式攒批（Opportunistic Batching）**：请求写入 BufferQueue 后会发出通知，唤醒空闲的消费流程。
有空闲执行名额时，消费流程通过拉取 API 从一个 Partition 拉取最多 `BatchSize` 条请求（默认 128 条），随后分发这一批。
如果当前不足一批，就直接取出已有请求，不额外等待凑满。

`RequestBatchCoordinator<TRequest>` 已改为内部类型，原来直接引用它的代码需改用公开的 `IRequestBatcher<TRequest>` 接口。

调用方通过 DI 获取 `IRequestBatcher<TRequest>` 或 `IRequestBatcher<TRequest, TResponse>`，提交请求并等待各自的结果。

调度循环分发一个批次后会继续运行。只要还有空闲名额，就可以继续拉取和分发下一批，无需等待刚分发的批次完成。
每一批独占一个执行名额，处理结束后归还。

**有空闲执行名额，但所有 Partition 都没有数据时，调度循环等待新数据通知。名额用满时，循环等待空位；
批次完成或上调并发上限后，都可能继续分发。**

这个过程不依赖定时轮询，也没有固定的收集窗口。有空闲名额时，等待主要来自唤醒和调度；名额占满时，请求仍需排队。
`BatchSize` 只限制每批的最大数量：低流量时一批可能只有一个请求，请求短时间集中到达时则可能合并同一 Partition 中的多个请求。

本地验证时，如果没有其他调用方并发提交，在循环中逐条 `await ExecuteAsync(...)`，前一条完成后才提交下一条，
就无法观察到请求合并。可以让有限数量的请求并发提交，再观察 Handler 实际收到的批大小；并发提交也不保证所有请求
进入同一个批次，或每批都达到 `BatchSize`。

**较低的 `MaxConcurrency` 可能让请求在等待执行名额期间自然积累**；名额释放后，再将当时已经排队的请求合并处理。
**这是并发控制带来的排队，不是为了凑批额外等待。** 即使 `MaxConcurrency = 1`，
**有空闲名额且队列中只有一个请求时，也会处理这个请求，不会等到 `BatchSize` 个请求到齐。**
参数取舍见[Partition 与 MaxConcurrency 的配置建议](#partition-与-maxconcurrency-的配置建议)；低并发下的吞吐估算和内部拆批示例见
[拆分调用时，分别估算两层并发](#拆分调用时分别估算两层并发)。

![机会式合并流程图](docs/assets/request-batcher-opportunistic-merging.zh-CN.svg)

图中展示正常消费流程，省略了取消与停止分支。[BufferQueue 的消费循环](https://github.com/eventhorizon-cli/BufferQueue/blob/c276547046223c1d62a13e0537b013622c775266/src/BufferQueue/BufferPullConsumer.cs)
会在进入等待前检查通知版本；如果这期间有新数据通知到达，就重新尝试拉取，避免漏掉唤醒。

请求仅保存在进程内，进程故障后无法恢复尚未完成的请求。

> **调用方无需先收集请求，也能获得批量处理。** 多个调用方可以并发地各自提交一个
> `TRequest`；RequestBatcher 会将同一 Partition 中已排队的零散请求合并为最多 `BatchSize` 项的处理批次。
> `ExecuteAsync(IEnumerable<TRequest>)` 只是额外的提交方式，并不是产生批量处理的前提。

## 适用场景

**优先推荐用于彼此独立的只读查询**，例如数据库查询、缓存读取和下游批量查询 API。这类请求通常更容易合批，
Handler 还可以在同一批次内对查询条件相同的请求去重，例如只查询一次重复的商品 ID。前提是请求彼此独立、
可以接受在内存中短暂排队，且下游一次处理多项确实更高效：

- 按多个 ID 批量查询数据库、批量读取缓存，或调用下游批量查询接口；
- 请求在短时间内大量到达，需要限制内部队列容量和下游并发量；
- 可以在同一处理批次内合并相关请求，且正确性不依赖 Handler 执行顺序。

## 需要谨慎考虑的场景

**批量写入。** 批量 `INSERT`、`UPDATE`、`UPSERT` 和缓存写入可以使用，但应用需要自行处理跨批次并发写入冲突和事务边界；涉及重试时，还需保证操作的幂等性。
即使 Partition Key 相同，不同 Handler 批次也可能并发执行。如果一次 Handler 调用只成功一部分会造成数据不一致，
应由 Handler 在同一个事务中完成该批更新。一次提交可能拆成多个 Handler 批次，因此每个 Handler 各自使用事务，
并不能保证整次提交的原子性。RequestBatcher 只负责传递 Handler 的处理结果，不会回滚已经提交的数据，也无法在进程故障后恢复待处理请求。

**Redis 场景不一定适合。** StackExchange.Redis 已支持流水线和连接复用，合批节省的开销未必能抵消
RequestBatcher 的入队、调度和结果分发成本；`BatchSize`、`MaxConcurrency` 等参数设置不当，还可能降低吞吐、
增加尾延迟。若调用方已有一组 Key，可优先直接使用 `MGET`/`MSET`；合并零散请求前，应与直接使用 Redis 客户端
的方式对比吞吐、P95/P99 延迟和内存分配，再决定是否引入。

## 不适用场景

RequestBatcher 既不是持久化后台队列，也不是事务协调器：

- 已接收的请求必须在进程故障后仍可恢复。此时应使用持久化存储或可靠消息队列。
- 操作必须随调用方事务一起提交或回滚。应将它留在原事务中。
- 下游操作必须依赖自动重试，或必须保证副作用恰好执行一次（exactly-once）。RequestBatcher 不提供这些保证。
- 下游操作必须等待最小批量凑齐，或者依赖固定的收集窗口。RequestBatcher 会直接处理当前已排队的请求。
- 单个调用方断开、超时或取消后，正在执行的下游操作也必须立即停止。一个处理批次可能包含来自多个调用方的
  请求，因此单个调用方的 `CancellationToken` 不会传给 Handler，也不能取消这个共享的 Handler 调用。

## 安装与 DI 注册

```bash
dotnet add package RequestBatcher
```

包支持 `net8.0` 和 `net10.0` 目标框架，可用于 .NET 8 和 .NET 10 应用。

**当前版本不提供 NativeAOT 发布或裁剪支持。**

支持两种注册方式：

- **Handler 类型**：使用 `AddRequestBatcher` 注册 Handler 类型并指定生命周期，适合将处理逻辑放在独立类中。
- **委托 Handler**：使用 `AddDelegateRequestBatcher` 注册，在 `ExecuteAsync` 时传入静态委托，所需服务通过参数注入。**不支持 NativeAOT 或裁剪。** 详见[委托 Handler](#委托-handler)。

使用 `int`、`string` 等基础类型作为请求时，建议使用 [Named RequestBatcher](#named-requestbatcher-与基础类型请求)，通过名称区分使用相同请求类型的不同业务。

### 快速开始

在 ASP.NET Core 空项目（`dotnet new web`）中安装上面的包，然后用下面完整示例替换 `Program.cs`。示例使用内存中的
商品目录和默认的单 Partition，不需要数据库。

```csharp
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRequestBatcher<PriceLookup, decimal?, CatalogHandler>(ServiceLifetime.Singleton);

var app = builder.Build();
app.MapGet("/prices/{productId:long}", async (
    long productId,
    IRequestBatcher<PriceLookup, decimal?> batcher,
    CancellationToken cancellationToken) =>
{
    var price = await batcher.ExecuteAsync(new PriceLookup(productId), cancellationToken);
    return price is { } value ? Results.Ok(value) : Results.NotFound();
});
app.Run();

public sealed record PriceLookup(long ProductId);

public sealed class CatalogHandler : IRequestBatchHandler<PriceLookup, decimal?>
{
    private static readonly Dictionary<long, decimal> Prices = new() { [101] = 17.90m };

    public ValueTask HandleAsync(
        IReadOnlyList<RequestBatchEntry<PriceLookup, decimal?>> entries,
        CancellationToken cancellationToken = default)
    {
        entries.SetResponses(request => Prices.TryGetValue(request.ProductId, out var price) ? price : null);

        // Alternatively, replace the call above with per-entry assignment.
        // foreach (var entry in entries)
        // {
        //     entry.SetResponse(Prices.TryGetValue(entry.Request.ProductId, out var price) ? price : null);
        // }

        return ValueTask.CompletedTask;
    }
}
```

运行 `dotnet run --urls http://localhost:5080`，然后请求 `GET http://localhost:5080/prices/101`，会得到 `17.90`；
未知商品返回 `404`。即使每个调用方只提交一个请求，Handler 仍会收到一个列表；并发调用方可能共享同一个处理批次。
实际应用可以将内存目录替换为下游批量操作，参见[Handler 类的 PostgreSQL 示例](samples/RequestBatcher.Deduplication)或
[委托 PostgreSQL 示例](samples/RequestBatcher.Delegates)。

**带返回值的 Handler 必须在成功完成前，为每个 Entry 显式设置且仅设置一次响应。** 显式设置 `null` 也是有效响应。
遗漏赋值会使整个 Handler 批次失败。提交返回的 Task 会等待实际处理结果；失败和取消行为见[请求处理流程](#请求处理流程)。

`AddRequestBatcher` 会将 Handler、协调器和内部 BufferQueue Topic 注册到现有的 `IServiceCollection` 中。应用无需
直接配置 BufferQueue，RequestBatcher 也不会创建嵌套的 Service Provider。

`Scoped` 和 `Transient` Handler 会在每个处理批次专属的异步作用域中解析一次。`Singleton` Handler 会跨批次
复用；当 `MaxConcurrency > 1` 时，它必须保证线程安全。

Handler 不会继承调用方的 `ExecutionContext`，批次作用域也独立于 HTTP 请求作用域。处理所需的数据应通过请求对象显式传递，
详见 [Handler 的 ExecutionContext](#handler-的-executioncontext)。

### Partition Key 路由

Partition Key 是一项可选的路由规则，用于将相关请求路由到同一 Partition：

```csharp
options.MaxConcurrency = 4;
options.UsePartitionKey(query => query.ProductId, partitionCount: 8);
```

数值键的值必须是有限整数，字符串键不能为 `null`。相同的键值会路由到同一 Partition。不同键值仍可能落入
同一 Partition，因此键值与 Partition 不是一一对应关系。

Partition 路由只决定请求进入哪个 Partition：它不会强制同一键值的全部请求进入同一个处理批次，也不会自动去重。
RequestBatcher 不提供全局、Partition 内或 Partition Key 级别的 Handler 执行顺序保证；Partition 路由只是路由规则，
不能保证串行执行或互斥。

字符串路由使用完整键值，共同前缀本身不会强制不同键值进入同一 Partition。具体分区归属由内部实现决定，
可能随版本变化；同一个 Batcher 实例中的相同键值仍会路由到同一 Partition。这些变化可能影响处理批次
的组成，以及 Handler 在单个批次内能减少多少重复处理。

### Partition 与 MaxConcurrency 的配置建议

**`UsePartitionKey(selector, partitionCount: 1)` 与不配置 `UsePartitionKey` 的运行行为相同。**
设置为 `1` 会清除已配置的 Key 路由且不调用选择器；小于 `1` 会抛出 `ArgumentOutOfRangeException`，选择器仍不能为 `null`。
单 Partition 仍能提供多个并发执行的 Handler 批次。

**默认使用 1 个 Partition；没有明确的按 Key 路由需求和压测收益，就不要增加 Partition。** 增加 Partition 不会增加 Handler 执行名额。
每次拉取只读取一个 Partition。**流量不足时，多 Partition 可能把原本可合并的请求拆散；即使调用方已经批量提交，也可能形成更多小批次，增加 Handler 和下游调用次数。**
[性能调优与压测](#性能调优与压测)中的两个独立实验测量了这种取舍。

**除非已慎重评估排队延迟和下游限制，否则不建议将 `MaxConcurrency` 设为 `1`；通常可以从 `2` 开始。** 执行名额过多时，已到达的请求可能更早被
取走，形成更多小批次，减少合并和去重的机会；过低则可能增加排队。应选择能满足吞吐和延迟目标的较小值。

**较低并发有利于合并，但也可能增加尾延迟。** 尤其在 `MaxConcurrency = 1` 时，一个慢批次会占住唯一的执行名额，
后续请求只能排队，即使流量很低也一样。设置为 `2` 后，一个批次等待 I/O 时，后续批次仍有机会执行。
Handler 内使用 `Task.WhenAll` 时，还要等最慢的子查询完成才能释放名额。
压测时应同时比较实际批大小、去重后的查询量、下游调用次数和端到端 P95/P99，判断减少的下游工作量是否值得付出额外等待。
如果实测吞吐或延迟仍不达标，再逐步提高，同时确认下游能承受增加的并发调用。

**Handler 并发低，不等于能处理的请求量少。** 一个 Handler 批次可以处理多个请求，内部也可以拆成小批并行调用下游，
因此较低的 `MaxConcurrency` 仍可能支撑较高流量。实际能力取决于批大小、Handler 耗时，以及下游能承受的调用量和并发度，
见[拆分调用时，分别估算两层并发](#拆分调用时分别估算两层并发)。

需要按 Key 路由时，再通过 `UsePartitionKey` 显式设置 Partition 数量。下面配置使用 8 个队列 Partition，共享
4 个 Handler 执行名额：

```csharp
builder.Services.AddRequestBatcher<ProductQueryItem, ProductBatchHandler>(
    ServiceLifetime.Scoped,
    options =>
    {
        // 单 Pod 的 Handler 批次并发上限。6 个 Pod x 4 个名额 = 集群最多 24 个 Handler 批次并发。
        options.MaxConcurrency = 4;
        options.BatchSize = 100;
        options.MaxPendingRequests = 5_000;

        // 只负责路由和局部性。8 个队列 Partition 与 4 个执行名额相互独立。
        options.UsePartitionKey(item => item.ProductId, partitionCount: 8);
    });
```

`partitionCount` 决定请求分布在哪些队列中，相同键值始终路由到同一 Partition。`MaxConcurrency` 限制同一个
批处理服务中同时执行的 Handler 批次数，所有 Partition 共享这些名额。同一 Partition 也可以同时执行多个批次。

### 动态调整 MaxConcurrency

下面以 `appsettings.json` 中的 `Reloadable` 配置节为例。配置源和配置节名称由应用决定，以下 Handler 类和委托的
注册方式选择一种即可。Handler 类示例使用[命名注册示例](#named-requestbatcher-与基础类型请求)中的 `PriceByIdHandler`。

```csharp
builder.Services.AddRequestBatcher<int, decimal?, PriceByIdHandler>(
    "price",
    ServiceLifetime.Scoped,
    options =>
    {
        options.MaxConcurrency = 2;
        options.BindReloadableOptions(
            builder.Configuration.GetSection("Batchers:Price:Reloadable"));
    });
```

委托 Handler 也可以使用相同的配置节。无返回值和带返回值的 Batcher、默认注册和命名注册均支持动态调整
`MaxConcurrency`：

```csharp
builder.Services.AddDelegateRequestBatcher<int, decimal?>(
    "price",
    options =>
    {
        options.MaxConcurrency = 2;
        options.BindReloadableOptions(
            builder.Configuration.GetSection("Batchers:Price:Reloadable"));
    });
```

示例 `appsettings.json`：

```json
{
  "Batchers": {
    "Price": {
      "Reloadable": {
        "MaxConcurrency": 2
      }
    }
  }
}
```

`Reloadable` 目前仅支持动态调整 `MaxConcurrency`，同一配置节里的其他键会被忽略。注册时的 `MaxConcurrency`
是回退值，必须大于 0，并在注册时校验；未显式设置时默认值为 `1`。本例将回退值设为 `2`。如果重载配置中没有
`MaxConcurrency`，或首次读取的值无效，就使用经过校验的注册值。

应用需要使用支持重载通知的配置源，例如设置了 `reloadOnChange: true` 的 JSON 配置源。将有效的
`Batchers:Price:Reloadable:MaxConcurrency` 从 `2` 改为 `8` 后，如果最终配置值发生变化，配置源发出重载通知时，
队列中的请求可以使用新增名额，无需等待原来的 Handler 批次结束。降低上限时，已开始的 Handler 批次继续执行；
只有当前批次数低于新上限时，才会分发新批次。

删除 `MaxConcurrency` 后，如果其他配置层也没有该键，就恢复到注册时经过校验的值。如果更新的值无效，Batcher 会保留
上一次生效的上限并记录告警；成功变更会记录 Batcher 标识和新旧上限。

### 参数说明

| 选项 | 默认值 | 行为 |
| --- | ---: | --- |
| `BatchSize` | `128` | 单次 Handler 调用包含的请求数量上限。 |
| `MaxConcurrency` | `1` | Handler 批次最大并发数，与按键路由的 Partition 数量相互独立。通常建议显式设置为 `2` 作为起点，保留 `1` 前应慎重评估。 |
| `MaxPendingRequests` | `8192` | 内部 BufferQueue 中尚未被拉取执行的请求容量上限。 |
| `FullMode` | `Wait` | `Wait` 在容量不足时等待；超过容量的显式提交按输入顺序分段。`Fail` 要求整组立即容纳，否则整组失败且一个请求也不会入队。 |
| `UsePartitionKey(selector, partitionCount)` | 未配置（单 Partition） | `partitionCount` 至少为 1；设为 1 时关闭按 Key 路由且不调用选择器，大于 1 时将相同键值的请求路由到同一 Partition。 |

Handler 执行不保证顺序，包括 `MaxConcurrency = 1` 的情况。

## API 概览

响应包装类型为 `RequestBatchEntry<TRequest, TResponse>`。它包含原始请求和响应槽位；带返回值的 Handler
需要为每个 Entry 设置一个结果。

### 无返回值 API

当调用方只需要知道 Handler 是否成功完成时，使用 `IRequestBatcher<TRequest>`：

```csharp
public interface IRequestBatcher<in TRequest>
{
    // 提交一个请求，等待它实际的 Handler 处理结果。
    Task ExecuteAsync(TRequest request, CancellationToken cancellationToken = default);

    // 提交调用方已有的一组请求；返回的 Task 等待整次提交完成。
    Task ExecuteAsync(
        IEnumerable<TRequest> requests,
        CancellationToken cancellationToken = default);
}

public interface IRequestBatchHandler<TRequest>
{
    // 处理一个批次；成功返回后，该批次中的所有请求都会完成。
    ValueTask HandleAsync(
        IReadOnlyList<TRequest> requests,
        CancellationToken cancellationToken = default);
}
```

### 带返回值 API

当每个请求都需要一个强类型返回值时，使用 `IRequestBatcher<TRequest, TResponse>`：

```csharp
public interface IRequestBatcher<in TRequest, TResponse>
{
    // 提交一个请求，返回它的强类型结果。
    Task<TResponse> ExecuteAsync(
        TRequest request,
        CancellationToken cancellationToken = default);

    // 提交一组请求，返回结果的顺序与输入序列保持一致。
    Task<IReadOnlyList<TResponse>> ExecuteAsync(
        IEnumerable<TRequest> requests,
        CancellationToken cancellationToken = default);
}

public interface IRequestBatchHandler<TRequest, TResponse>
{
    // 处理一个批次，并为每个条目设置且仅设置一个结果。
    ValueTask HandleAsync(
        IReadOnlyList<RequestBatchEntry<TRequest, TResponse>> entries,
        CancellationToken cancellationToken = default);
}
```

RequestBatcher 只会在内部等待每次 Handler 调用返回的 `ValueTask` 一次，不会将它返回给调用方。同步完成的 Handler
可以因此避免分配 `Task`；普通异步 I/O 仍可直接使用 `async ValueTask` 实现。

### 设置返回值

`SetResponse` 为单个 Entry 设置响应；`SetResponses` 是为整个 Handler 批次设置响应的扩展方法，支持结果工厂和有序结果序列
两个重载。以下仅列出签名，省略实现：

```csharp
public sealed class RequestBatchEntry<TRequest, TResponse>
{
    public TRequest Request { get; }

    public void SetResponse(TResponse response);
}

public static class RequestBatchEntryExtensions
{
    public static void SetResponses<TRequest, TResponse>(
        this IReadOnlyList<RequestBatchEntry<TRequest, TResponse>> entries,
        Func<TRequest, TResponse> responseFactory);

    public static void SetResponses<TRequest, TResponse>(
        this IReadOnlyList<RequestBatchEntry<TRequest, TResponse>> entries,
        IEnumerable<TResponse> responses);
}
```

结果工厂按 Entry 顺序接收原始请求，先计算全部响应，再执行赋值。有序结果序列的数量必须与 `entries` 一致，且每个位置
都对应同一位置的请求。每个 Entry 只能赋值一次，请选择一种赋值方式；响应类型允许为空时，可以显式设置 `null`。

## 无返回值批处理

先定义请求类型和批量 Handler：

```csharp
public sealed record OrderWriteRequest(long OrderId, decimal Amount);

public interface IOrderStore
{
    Task WriteBatchAsync(
        IReadOnlyList<OrderWriteRequest> requests,
        CancellationToken cancellationToken);
}

public sealed class OrderWriteBatchHandler(IOrderStore store)
    : IRequestBatchHandler<OrderWriteRequest>
{
    public async ValueTask HandleAsync(
        IReadOnlyList<OrderWriteRequest> requests,
        CancellationToken cancellationToken = default)
    {
        await store.WriteBatchAsync(requests, cancellationToken);
    }
}
```

注册时同时指定 Handler 和生命周期；最小配置只需设置批次上限：

```csharp
services.AddRequestBatcher<OrderWriteRequest, OrderWriteBatchHandler>(
    ServiceLifetime.Scoped,
    options =>
    {
        options.MaxConcurrency = 4;
        options.BatchSize = 256;
        options.MaxPendingRequests = 5_000;
        options.UsePartitionKey(request => request.OrderId, partitionCount: 8);
    });
```

在常规应用服务中注入 `IRequestBatcher<TRequest>`：

```csharp
public sealed class OrderService(IRequestBatcher<OrderWriteRequest> batcher)
{
    public Task SaveAsync(
        OrderWriteRequest request,
        CancellationToken cancellationToken = default) =>
        batcher.ExecuteAsync(request, cancellationToken);
}
```

`SaveAsync` 直接返回 RequestBatcher 创建的 `Task`。只有 Handler 完成包含该请求的批次后，这个 `Task` 才会
完成；调用方无需知道请求进入了哪个批次或 Partition。

## 带返回值批处理

如果每个请求都需要返回一个值，请使用带返回值的 API。Handler 接收由
`RequestBatchEntry<TRequest, TResponse>` 包装的条目列表；每个条目都包含原始请求和返回值槽位，其中 `entry.Request`
是原始的 `TRequest`。下面的示例使用标准 LINQ
`Distinct`，先在当前处理批次内合并重复的商品 ID，再查询存储层：

```csharp
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RequestBatcher;

public sealed record PriceQuery(long ProductId);
public sealed record PriceQuote(long ProductId, decimal Price);

public interface IPriceStore
{
    // 存储层对每个请求的 ID 最多返回一条结果，返回顺序不固定。
    Task<IReadOnlyList<PriceQuote>> FindAsync(
        IEnumerable<long> productIds,
        CancellationToken cancellationToken);
}

public sealed class PriceQueryHandler(IPriceStore store)
    : IRequestBatchHandler<PriceQuery, PriceQuote?>
{
    public async ValueTask HandleAsync(
        IReadOnlyList<RequestBatchEntry<PriceQuery, PriceQuote?>> entries,
        CancellationToken cancellationToken = default)
    {
        var keys = entries
            .Select(entry => entry.Request.ProductId)
            .Distinct()
            .ToArray();
        var prices = await store.FindAsync(
            keys,
            cancellationToken);
        var pricesByProductId = prices.ToDictionary(price => price.ProductId);

        entries.SetResponses(request => pricesByProductId.GetValueOrDefault(request.ProductId));

        // 如果不需要查询去重，可以删除 Distinct()，保留同一个响应工厂。
        // 也可以将上面的查询和赋值替换为下面两种方式之一：
        // 1. 查询所有请求 ID，再逐个为条目设置结果：
        // var prices = await store.FindAsync(entries.Select(entry => entry.Request.ProductId), cancellationToken);
        // var pricesByProductId = prices.ToDictionary(price => price.ProductId);
        // foreach (var entry in entries)
        // {
        //     entry.SetResponse(pricesByProductId.GetValueOrDefault(entry.Request.ProductId));
        // }
        // 2. 已经得到与输入顺序对齐的结果序列时，使用按输入顺序赋值的重载：
        // var prices = await store.FindAsync(entries.Select(entry => entry.Request.ProductId), cancellationToken);
        // var pricesByProductId = prices.ToDictionary(price => price.ProductId);
        // var orderedResponses = entries
        //     .Select(entry => pricesByProductId.GetValueOrDefault(entry.Request.ProductId))
        //     .ToArray();
        // entries.SetResponses(orderedResponses);
        // 不要将原始后端结果直接传给按顺序赋值的重载：结果可能无序，也可能缺少某些请求的 ID。
    }
}

public sealed class PriceService(IRequestBatcher<PriceQuery, PriceQuote?> priceBatcher)
{
    public Task<PriceQuote?> FindAsync(
        long productId,
        CancellationToken cancellationToken = default) =>
        priceBatcher.ExecuteAsync(new PriceQuery(productId), cancellationToken);

    public Task<IReadOnlyList<PriceQuote?>> FindManyAsync(
        IEnumerable<PriceQuery> requests,
        CancellationToken cancellationToken = default) =>
        priceBatcher.ExecuteAsync(requests, cancellationToken);
}
```

先在应用现有的服务集合中注册应用自己的 `IPriceStore` 实现（示例中写作 `PriceStore`）和 Batcher，再在应用服务中注入
`IRequestBatcher<PriceQuery, PriceQuote?>`。可运行的 [PostgreSQL Web API 示例](samples/RequestBatcher.Deduplication)
则使用 Dapper 和 PostgreSQL 实现了一个独立的命名价格查询管线：它接收 `int` ID，返回 `decimal?`，并将 ID
扩展为 `long` 查询 PostgreSQL 的 `bigint` 列。上面的 `PriceQuery` 示例仍是通用的结构化请求示例：

```csharp
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

services.AddScoped<IPriceStore, PriceStore>();
services.AddRequestBatcher<PriceQuery, PriceQuote?, PriceQueryHandler>(
    ServiceLifetime.Scoped,
    options =>
    {
        options.MaxConcurrency = 4;
        options.BatchSize = 100;
        options.MaxPendingRequests = 5_000;
        options.UsePartitionKey(query => query.ProductId, partitionCount: 8);
    });
```

**无论使用 Handler 类还是委托，带返回值的 Handler 都必须在成功结束前，为每个 Entry 显式设置且仅设置一次响应。**
框架会在 Handler 完成后检查是否有遗漏；任何 Entry 未设置响应，都会引发 `InvalidOperationException`，
并使该 Handler 批次中的所有请求失败。响应类型允许为空时，显式设置 `null` 也算已设置；校验检查的是是否赋值。

示例使用标准 LINQ `Distinct`，只为当前
Handler 调用中的每个不同商品 ID 查询一次存储层。`Distinct` 也支持匿名组合键、值元组和自定义相等比较器。存储层未
返回的商品 ID 会映射为 `null`。

**去重只发生在当前 Handler 批次内**：它不会合并不同处理批次或不同队列 Partition 中的条目。示例中的 Handler 先将后端返回的
无序结果按商品 ID 建立字典，再通过 `SetResponses` 的结果工厂为每个 Entry 查找对应结果，因此重复商品 ID 会得到相同返回值。

所有返回值计算成功后才会统一赋值；结果工厂抛出异常不会留下部分赋值。引用类型结果会被共享，不会复制。

如果不需要去重，移除 `Distinct()` 并保留相同的结果工厂即可。还可以逐个调用
`entry.SetResponse(response)`，或先生成严格按原始输入顺序排列、包含重复和缺失请求位置的结果，再调用
`entries.SetResponses(responses)`。

后端返回无序结果时，可以使用上述字典配合结果工厂回填；按顺序赋值的重载不能直接接收后端原始行。显式批量重载即使将请求拆到多个
处理批次或队列 Partition，仍会按输入顺序返回结果。
只有 Handler 成功完成、对应请求的返回值已设置，且 Handler 作用域成功释放后，调用方的 `Task<TResponse>` 才会成功完成。

### 示例：合并重复查询请求

同一批次中的多个 `PriceQuery` 可能查询相同的 `ProductId`。Handler 先对商品 ID 去重，再执行一次批量查询，
最后按 `ProductId` 将结果回填给每个原始请求，包括重复请求。回填不依赖数据库返回顺序。

按 `ProductId` 路由会让相同商品的请求进入同一 Partition，但不保证进入同一批次。
**去重只作用于当前 Handler 批次**；不同批次仍可能查询同一个商品，这不是跨批次缓存。

可运行的 [PostgreSQL Web API 示例](samples/RequestBatcher.Deduplication)使用命名的 `int` 价格查询管线展示了完整流程：
`PriceQueryHandler` 将当前批次的 `int` ID 扩展为 `long`，使用 `Distinct()` 去重并查询 PostgreSQL，建立商品 ID 到
结果的字典，再通过 `entries.SetResponses(id => pricesById.GetValueOrDefault(id)?.Price)` 回填结果；商品不存在时返回
`null`。去重只发生在当前 Handler 批次内。

## 显式批量提交

调用方已经持有多个请求时，可以一次提交：

```csharp
await batcher.ExecuteAsync(orderWriteRequests, cancellationToken);
```

RequestBatcher 会先为请求序列创建快照，再统一提交给内部队列。`Wait` 模式下，请求数量不超过
`MaxPendingRequests` 时，会等到队列有足够空间后将整组请求一起入队；超过该上限时，会按输入顺序分段，每段最多
`MaxPendingRequests` 个请求，等待队列腾出足够空间后依次入队。`Fail` 模式下，如果队列剩余空间不足以容纳整组
请求，就立即拒绝整组请求。

返回的 `Task` 会等待本次提交中的所有请求。**即使只有一个 Partition，一次批量提交也不保证只调用一次 Handler，仍可能被拆成多个处理批次。**
Handler 每次最多处理 `BatchSize` 个请求，并按拉取时队列中的请求组批，不保留调用方的分组边界；配置多个 Partition 时，还可能因逐项路由而拆批。

> **显式批量提交不是 Partition 边界。** 配置多个 Partition 后，RequestBatcher 会逐项路由，并不会将整次提交
> 强制放入同一 Partition。未配置 Partition Key，或每项请求计算出相同的 Partition Key 时，整组请求才会落在同一个
> Partition。`MaxConcurrency = 1` 只限制 Handler 并发数，不会合并带有不同 Key 的 Partition。

## 单条提交与显式批量提交

本文中的**提交**是指调用方执行一次 `ExecuteAsync`；**处理批次**是指一次 `HandleAsync` 收到的
`IReadOnlyList<TRequest>` 或 `IReadOnlyList<RequestBatchEntry<TRequest, TResponse>>`。

**提交和处理批次不是同一个边界。**

| 行为 | 单条提交 | 显式批量提交 |
| --- | --- | --- |
| 输入 | 直接提交传入的 `TRequest`。 | 枚举一次序列并创建快照；空序列立即完成。 |
| 容量 | 占用一个请求的排队空间。 | `Wait` 等待队列有足够空间后入队，超过容量上限的请求组会按输入顺序分段入队；`Fail` 在无法立即容纳整组请求时拒绝整组。 |
| 路由 | 按当前路由模式处理这个请求。 | 每个请求独立路由，因此一次提交可以跨多个 Partition。 |
| Handler 调用 | 可能与同一 Partition 中已排队的其他请求一起交给 Handler。 | 不形成处理批次边界；请求可按 Partition 和 `BatchSize` 拆分，并可能并行执行。 |
| 完成 | 返回的 `Task` 表示这个请求的实际处理结果。 | 返回的 `Task` 等待本次提交中的每个请求。 |
| 失败 | 这次 Handler 调用失败时，该处理批次中的所有请求都会失败。 | 部分请求可能已经成功，其他处理批次仍可能失败；整组 `Task` 会失败，但不会回滚已经成功的操作。 |
| 取消 | 只能取消尚未交给 Handler 的请求。 | 同一个 `CancellationToken` 用于整组中的每个请求；尚未分发的请求可以取消，已分发的请求继续返回实际结果。 |

## Named RequestBatcher 与基础类型请求

请求可以直接使用商品 ID。在同一个服务集合中，同一请求类型最多注册一个未命名 Batcher，也可以用不同名称注册多个
命名 Batcher。例如，`"price"` 和 `"stock"` 都可以使用 `int`，并与未命名的 `int` Batcher 共存。
各个 Batcher 拥有独立的 Handler、配置、队列容量和并发限制。

同一请求类型与名称只能注册一次，即使响应类型不同，或分别使用 Handler 类型和委托注册也会冲突。
重复注册会抛出 `InvalidOperationException`；名称区分大小写，不能为 `null`、空字符串或纯空白。

```csharp
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

services.AddRequestBatcher<int, decimal?, PriceByIdHandler>(
    batcherName: "price",
    handlerLifetime: ServiceLifetime.Scoped,
    configure: options =>
    {
        options.BatchSize = 100;
        options.MaxConcurrency = 4;
        options.UsePartitionKey(id => id, partitionCount: 8);
    });

var batcher = serviceProvider.GetRequiredKeyedService<IRequestBatcher<int, decimal?>>("price");
var prices = await batcher.ExecuteAsync(new[] { 101, 102, 101 });
```

下面的 Handler 复用带返回值示例中的 `IPriceStore`，其实现仍需要在应用容器中注册：

```csharp
public sealed class PriceByIdHandler(IPriceStore store) : IRequestBatchHandler<int, decimal?>
{
    public async ValueTask HandleAsync(
        IReadOnlyList<RequestBatchEntry<int, decimal?>> entries,
        CancellationToken cancellationToken = default)
    {
        var ids = entries.Select(entry => (long)entry.Request).Distinct().ToArray();
        var prices = await store.FindAsync(ids, cancellationToken).ConfigureAwait(false);
        var pricesById = prices.ToDictionary(price => price.ProductId);
        entries.SetResponses(id => pricesById.GetValueOrDefault(id)?.Price);
    }
}
```

结果按输入顺序返回，重复 ID 各自保留一个结果，未找到的商品返回 `null`。输入列表仍可能被拆成多个 Handler 批次。
构造函数注入或 ASP.NET Core Controller Action 参数注入时，都可以在 Batcher 参数上标注
`[FromKeyedServices("price")]`。参见 [.NET 依赖注入中的 Keyed services](https://learn.microsoft.com/en-us/dotnet/core/extensions/dependency-injection/overview#keyed-services)
和 [使用 `FromKeyedServices` 注入 Action 参数](https://learn.microsoft.com/en-us/aspnet/core/mvc/controllers/dependency-injection?view=aspnetcore-8.0#action-injection-with-fromkeyedservices)。

在应用服务构造函数中注入命名 Batcher，并通过 `services.AddScoped<PriceLookup>()` 注册该服务。
属性中的 `"price"` 与注册 Batcher 时使用的名称一致：

```csharp
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

public sealed class PriceLookup(
    [FromKeyedServices("price")] IRequestBatcher<int, decimal?> batcher)
{
    public Task<IReadOnlyList<decimal?>> FindAsync(
        IEnumerable<int> productIds,
        CancellationToken cancellationToken = default) =>
        batcher.ExecuteAsync(productIds, cancellationToken);
}
```

在 MVC Controller Action 参数中也可以使用同一个属性：

```csharp
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

[ApiController]
[Route("api/prices")]
public sealed class PricesController : ControllerBase
{
    [HttpPost("query")]
    public Task<IReadOnlyList<decimal?>> FindAsync(
        [FromBody] int[] productIds,
        [FromKeyedServices("price")] IRequestBatcher<int, decimal?> batcher,
        CancellationToken cancellationToken) =>
        batcher.ExecuteAsync(productIds, cancellationToken);
}
```

使用 MVC Controller 时注册 `AddControllers()` 并调用 `MapControllers()`。当前 PostgreSQL 示例使用 Minimal API，
同样在 Endpoint 参数上标注 `[FromKeyedServices("price")]`。无返回值重载也支持 `batcherName`。

默认服务继续使用原有不带名称的重载。各个 Batcher 的参数通过注册回调配置。绑定可重载配置后，可以在运行时调整
`MaxConcurrency`，其他参数在注册后保持固定。
`UsePartitionKey` 仅负责选定 Batcher 内部的请求路由，不负责选择 Batcher，也不保证 Handler 批次串行执行。

[命名与默认注册的性能对比](docs/evaluations/named-batching/README.md)保持请求、响应类型、Handler 和批处理配置一致，
分别测量 Singleton、Scoped Handler 下的逐条提交与显式批量提交。

可运行的 [PostgreSQL 示例](samples/RequestBatcher.Deduplication) 使用名为 `"price"` 的 `int` 请求和 `decimal?`
响应，查询时将 ID 扩展为 PostgreSQL `bigint`，并提供 `POST /prices/query` 接收 JSON `int[]`。

## 委托 Handler

委托 Handler 适合逻辑较简单的批处理场景，例如批量查询和结果回填。在 `ExecuteAsync` 调用处使用静态 Lambda、
静态匿名方法、静态局部函数或静态方法组，可以将请求提交与处理逻辑放在一起，便于结合调用上下文阅读和修改。
处理逻辑较复杂，或需要多处复用、独立组织测试时，更适合使用单独的 `IRequestBatchHandler` 类。

委托 Handler 的自动绑定依赖动态代码，不支持 NativeAOT 或裁剪。

**Handler 必须使用静态实现，不捕获局部变量或实例状态**。Lambda、匿名方法和局部函数要显式加 `static`，
方法组应指向普通或泛型静态方法；所需服务通过参数注入。
委托可以直接传入，也可以通过变量、字段、参数、属性或工厂传递，支持显式创建、括号和类型转换。

注册时可以通过 `BindReloadableOptions` 绑定配置，目前仅支持[动态调整 `MaxConcurrency`](#动态调整-maxconcurrency)。

使用 `AddDelegateRequestBatcher` 注册请求、响应类型及批处理选项，不需要提供 Handler 类型：

```csharp
using Microsoft.Extensions.DependencyInjection;
using RequestBatcher;

services.AddKeyedScoped<IPriceStore, PriceStore>("catalog");
services.AddDelegateRequestBatcher<int, decimal?>(
    batcherName: "price",
    configure: options =>
    {
        options.BatchSize = 100;
        options.MaxConcurrency = 4;
    });

var batcher = serviceProvider.GetRequiredKeyedService<IRequestBatcher<int, decimal?>>("price");
var prices = await batcher.ExecuteAsync(
    new[] { 101, 102, 101 },
    static async ValueTask (
        IReadOnlyList<RequestBatchEntry<int, decimal?>> entries,
        [FromKeyedServices("catalog")] IPriceStore store,
        CancellationToken batchCancellation) =>
    {
        var ids = entries.Select(entry => (long)entry.Request).Distinct().ToArray();
        var rows = await store.FindAsync(ids, batchCancellation).ConfigureAwait(false);
        var pricesById = rows.ToDictionary(row => row.ProductId);
        entries.SetResponses(id => pricesById.GetValueOrDefault(id)?.Price);
    });
```

也可以将上面的 Lambda 替换为静态方法或静态局部函数。同一管线选择其中一种写法：

```csharp
var price = await batcher.ExecuteAsync(101, HandlePricesAsync);

static async ValueTask HandlePricesAsync(
    IReadOnlyList<RequestBatchEntry<int, decimal?>> entries,
    [FromKeyedServices("catalog")] IPriceStore store,
    CancellationToken batchCancellation)
{
    var ids = entries.Select(entry => (long)entry.Request).Distinct();
    var rows = await store.FindAsync(ids, batchCancellation).ConfigureAwait(false);
    var pricesById = rows.ToDictionary(row => row.ProductId);
    entries.SetResponses(id => pricesById.GetValueOrDefault(id)?.Price);
}
```

这里复用前文带返回值示例中的 `IPriceStore`，使用时需要注册自己的实现，示例中写作 `PriceStore`。
无返回值时，使用 `AddDelegateRequestBatcher<TRequest>()` 注册，Lambda 首参数改为 `IReadOnlyList<TRequest>`。
两种模式都通过 `ExecuteAsync` 扩展方法支持单条和显式列表提交。

对于 `int`、`string` 这类容易在多个业务中复用的请求类型，建议用 `batcherName` 区分业务管线。
例如，价格查询使用 `"price"`，其他同样以 `int` 为请求类型的业务使用各自的名称，避免共用管线时发生委托绑定冲突。
省略 `batcherName` 时，注册的是默认管线。

同一请求类型与名称只能选择一种注册模式：委托模式每次提交都传入 Handler；
原有 Handler 类型继续使用原有重载，`IRequestBatcher` 接口不增加成员。

该管线只绑定一个处理委托，后续传入相等的委托会复用绑定；传入不同委托会在入队前报错。
不同的 Handler 目标即使代码内容相同，也属于不同 Handler，应使用不同的 `batcherName`。并发首次调用只会绑定一次。
每条管线复用同一个委托，服务参数在每个实际执行批次中注入，不捕获调用方的请求作用域。

首参数必须是对应的批次列表类型。其余参数默认从 DI 解析必需服务，`[FromKeyedServices(key)]` 选择 Keyed 服务；
必须显式指定 Key，不支持继承 Key。
Web 应用也可以标注 `[FromServices]`，普通服务按约定注入，因此此标注可省略。Handler 可以完全省略批次生命周期的
`CancellationToken`；如果声明，只能声明一个，且不得写 `= default` 等默认值。这个注入的 Token 由批次共享，
与调用方可选的 `ExecuteAsync` `cancellationToken` 参数不同。支持返回 `void`、`Task` 或 `ValueTask`，拒绝 `async void`
和带返回值的 Task/ValueTask。每个响应条目仍需设置结果；列表即使被拆成多批，也会保留输入顺序、重复和缺失项。

委托 Handler 和绑定的委托始终是每条管线独立的单例，因此注册不提供 `ServiceLifetime` 参数。注入服务仍遵循各自的
DI 生命周期：Singleton 在容器内共享，Scoped 在同一批次内共享，Transient 每个参数分别解析。单例 Handler 不缓存
解析后的服务实例。原有类型 Handler 注册继续遵循显式指定的生命周期。

有服务参数时，每批创建并异步释放独立 DI Scope，释放完成后调用方才收到完成结果；没有服务参数则不创建 Scope。

**内置 Analyzer 提供基础的编译期检查**，两个诊断默认都作为编译错误报告：

- `RB0001`：能确定 Handler 来自非静态 Lambda、非静态局部函数或实例方法时，提示改用静态实现。
- `RB0002`：检查能确定的委托签名，包括批次列表类型、返回类型、参数修饰符和默认值，
  以及 `CancellationToken` 和 `[FromKeyedServices]` 的使用限制。

委托经过参数、属性或工厂传递后，Analyzer 可能无法确定它的目标。这类写法仍然允许使用，
调用方应保证最终传入的是静态实现。运行时会验证实际签名、服务绑定和委托是否与已绑定的委托一致，
但无法可靠区分源码中的静态 Lambda 与不捕获变量的普通 Lambda。
原有 Handler 调用不受影响，使用方也可以禁用 Analyzer。详见[委托 Handler 设计](docs/delegate-handlers-design.md)和
[性能对比](docs/evaluations/delegate-handlers/README.md)。

[独立的委托版 PostgreSQL 示例](samples/RequestBatcher.Delegates)使用委托 Handler 完成价格写入和
`POST /prices/query` 列表查询，每个静态 Lambda 都从批次 Scope 注入 Keyed Scoped `PriceStore`。
[原有示例](samples/RequestBatcher.Deduplication)继续单独展示 Handler 类的写法。

## 请求处理流程

1. 调用方通过 `ExecuteAsync(request)` 提交单个请求，或通过 `ExecuteAsync(requests)` 提交一组请求。
2. RequestBatcher 根据容量配置接收请求，并将每个请求路由到一个内存 Partition。
3. 有空闲执行名额时，内部 `BatchDispatchLoop` 从一个 Partition 拉取最多 `BatchSize` 个已排队请求，并自动提交队列消费进度。
   启用动态配置时，拉取返回后还会按最新上限取得名额，再分发批次。
4. 尚未分发就已取消的请求会被跳过，其余请求交给 Handler 处理；不同提交中的请求可能共享同一次 Handler 调用。
5. Handler 的处理结果会完成相应请求的 `Task`；显式批量提交的 `Task` 会等待该组所有请求完成。

一次显式批量提交可能跨越多个 Handler 批次。RequestBatcher 不会等待凑满 `BatchSize`，也没有固定的收集窗口；
有空闲执行名额时，会直接处理当前已排队的请求，即使只有一个请求。

![RequestBatcher 架构图](docs/assets/request-batcher-architecture.zh-CN.svg)

架构图展示了协调器、内存队列中的各个 Partition，以及每个已接收请求独立完成 `Task` 的处理路径。

### 容量与背压

`MaxPendingRequests` 是内部 BufferQueue 中仍处于排队状态的请求容量上限。分发循环拉取批次时会自动提交消费进度，
随后才启动 Handler。已拉取的请求不计入队列容量。动态降低并发时，已经分发的批次数可能暂时高于新上限，
正在进行的拉取最多还会产生一个等待执行名额的批次。显式提交超过该容量时的行为由 `FullMode` 决定，
等待容量的调用方不占用队列名额：

- `FullMode = Wait` 在队列空间不足时异步等待，并支持调用方在等待期间取消。
- `Wait` 模式下，一组请求的数量不超过 `MaxPendingRequests` 时，会等到队列能容纳整组请求后一起入队；超过时，
  按输入顺序分段，每段最多 `MaxPendingRequests` 个请求，等待队列腾出足够空间后依次入队。
  中途取消时，已分发的请求仍会继续处理，尚未分发的请求会被取消。
- `FullMode = Fail` 在队列剩余空间不足以容纳本次提交的全部请求时，立即拒绝整次提交，包括请求总数超过
  `MaxPendingRequests` 的情况。此时返回的 `Task` 会失败，异常为 `RequestBatchQueueFullException`，本次提交的请求
  均不会入队。

异步等待容量不会一直占用线程，但等待中的调用及其请求数据仍会占用内存。`MaxPendingRequests` 不限制这些等待者，
也不是整个应用的内存上限；需要控制入口积压时，应在调用方限制并发量或请求速率。

下面的代码可以替换快速开始中的 `app.MapGet`，保留其余代码。它使用默认的 `Wait` 模式，并在提交前启动一个 200 ms 的
取消计时器，同时保留 HTTP 请求本身的取消信号。200 ms 仅为演示值，应根据业务允许的等待时间调整：

```csharp
app.MapGet("/prices/{productId:long}", async Task<IResult> (
    long productId,
    IRequestBatcher<PriceLookup, decimal?> batcher,
    CancellationToken cancellationToken) =>
{
    using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    admissionCancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

    try
    {
        var price = await batcher.ExecuteAsync(new PriceLookup(productId), admissionCancellation.Token);
        return price is { } value ? Results.Ok(value) : Results.NotFound();
    }
    catch (RequestBatchQueueFullException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
```

如果希望容量不足时立即拒绝提交，将快速开始中的注册替换为以下配置。此时上面的 `catch` 会把队列满转换为 HTTP 503，
应用也可以在这里返回已有的缓存结果：

```csharp
builder.Services.AddRequestBatcher<PriceLookup, decimal?, CatalogHandler>(
    ServiceLifetime.Singleton,
    options => options.FullMode = RequestBatchFullMode.Fail);
```

**这个计时器可以取消容量等待和未分发的排队请求，不保证 `ExecuteAsync` 在 200 ms 内返回。** 如果请求已分发给 Handler，
即使计时器到期，提交 Task 仍会等待实际处理结果。示例没有捕获取消异常，由应用按自身约定处理；不要把 Handler 自身抛出的
取消异常一律判断为排队超时。

### 路由与调度

**内部队列的 Partition 数量不代表 Handler 并发数。** Partition 用于组织请求的排队和路由；所有 Partition 共享
`MaxConcurrency` 个 Handler 执行名额。同一 Partition 中的多个批次也可以并发执行。

未配置 `UsePartitionKey`，或指定 `partitionCount: 1` 时，内部只有一个 Partition，不按 Key 路由。
指定更大的 Partition 数量后，相同键值的请求会进入同一 Partition。数值键的值必须是有限整数，字符串键不能为 `null`。
相同键值仍可能分到不同 Handler 批次，路由不会自动去重，也不保证 Handler 的执行顺序。

下图展示固定并发配置下的调度流程。`P` 表示内部 Partition 数量，`H = MaxConcurrency` 表示同时执行的 Handler 批次数上限。

![内部调度流程](docs/assets/request-batcher-dispatch-scheduling.zh-CN.svg)

一个 `BatchDispatchLoop` 负责所有 Partition，有空闲名额时才会从队列拉取批次。启用动态配置时，拉取返回后按
最新上限取得名额再分发。执行名额在一次 Handler 批次调用完成后释放。有可用名额时，调度循环可以分发下一批，
无需等待其他正在执行的批次全部完成。

启用按 Key 路由时，队列会轮流尝试从各 Partition 拉取批次，跳过没有数据的 Partition；但不保证各 Partition
占用 Handler 的时间相等，也不保证不同键值之间公平。

Handler 会在分发调用链上执行，直到完成或遇到尚未完成的异步等待。在此之前的 CPU 密集计算或同步阻塞会
推迟其他批次的分发，即使仍有空闲执行名额。`MaxConcurrency` 是并发上限，不会自动将同步 Handler 代码并行化。

### Handler 的 ExecutionContext

**Handler 不会继承调用方的 `ExecutionContext`。** 一个处理批次可能包含多个调用方的请求，因此 Handler 不在其中某个调用方的
HTTP 请求上下文中运行。调用方设置的 `AsyncLocal` 值、`ILogger.BeginScope` 日志作用域、`Activity.Current` 和 Baggage
不会自动传入 Handler；也不能依赖 `IHttpContextAccessor.HttpContext` 读取原 HTTP 请求。

Handler 使用的批次 DI Scope 与 HTTP 请求的 DI Scope 相互独立。即使注入的是同一种 `Scoped` 服务，Handler 获取的也不是
原 HTTP 请求中的那个实例，不会带有调用方在该实例上设置的状态。处理所需的币种、语言或业务关联编号等数据，应在提交前
读取，并作为不可变值放进请求对象。不要通过传递整个 `HttpContext`、请求的 Service Provider 或请求作用域中的服务实例来
保留上下文，这些对象的生命周期仍属于原请求。

链路追踪通过 Span Link 关联提交与处理批次，不会恢复调用方的 `ExecutionContext`。Handler 内创建的 Span 会关联到当前批次
Span，详见[链路追踪](#链路追踪)。

### 完成与失败

- Handler 正常完成时，该处理批次中的所有请求均记为成功。一次显式批量提交的 `Task` 仍需等待本次提交中的全部请求，
  包括分配到其他 Handler 批次的请求。
- Handler 抛出非取消异常时，该处理批次中的所有请求均以原始异常失败。
- 带返回值的单条请求遇到 Handler 抛出的 `OperationCanceledException` 时，返回的 Task 为取消状态。
  等待该 Task 会抛出带原始 Token 的 `TaskCanceledException`，不保留原取消异常的实例、消息和派生类型。
- RequestBatcher 不会自动重试失败的 Handler。
- 显式批量重载会等待本次提交中的所有请求；只要涉及的某次 Handler 调用失败，最终 `Task` 就会失败。
- 一次显式批量提交可能跨越多个 Handler 调用。如果其中多次调用失败，`await` 会按普通 `Task` 语义抛出其中一个
  原始异常；所有不同的异常实例都可以从 `Task.Exception.InnerExceptions` 读取。同一次 Handler 异常即使影响
  多个请求，也只记录一次。

### 调用方取消

调用方取消只能移除尚未交给 Handler 的请求。一旦 Handler 开始执行，RequestBatcher 会返回实际处理结果，而不会
将调用方的 `Task` 改成已取消。这样可以避免取消状态掩盖已经发生的副作用。

传给 Handler 的 `CancellationToken` 属于 RequestBatcher 自身的处理生命周期，不属于任何一个调用方。因此，
一个调用方取消不会中止同一批中的其他请求。

即使已分发批次中的所有调用方都取消，也不会自动中止该批次。下游操作需要独立的超时配置。例如，可以将前文
`PriceQueryHandler` 中的 `store.FindAsync` 调用替换为：

```csharp
using var batchTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
batchTimeout.CancelAfter(TimeSpan.FromSeconds(2));
var prices = await store.FindAsync(keys, batchTimeout.Token).ConfigureAwait(false);
```

这里关联的是 Handler 收到的批次 Token，2 秒仅为演示值。存储实现需要将 Token 传给支持取消的下游调用；如果下游不响应
取消，计时器不能强制终止操作，还需按客户端或数据库驱动的能力配置超时。如果取消最终以 `OperationCanceledException`
从 Handler 抛出，带返回值的请求 Task 会按前述规则进入取消状态。

显式批量提交会将调用方传入的同一个 `CancellationToken` 应用于组内每个请求。因此取消后可能同时存在“尚未
分发而取消”的请求和“已经分发并继续执行”的请求。返回的 `Task` 仍会等待全部请求；其中存在失败时最终状态为
失败，否则只要有请求被取消，最终状态就是取消。已经完成的副作用不会回滚。

### 停止与释放

`DisposeAsync` 会停止接收新请求，处理完已经接收的所有提交（包括仍在等待容量的提交），再取消消费循环。
它会等待消费循环退出、批次清理完成后，才释放协调器持有的资源。
并发或重复调用会共享同一次释放操作。通过 `AddRequestBatcher` 注册时，由应用容器负责异步释放。
Handler 需要 DI 作用域时，应先停止提交并等待未完成的调用结束，再释放容器。
容器开始释放后，待执行的批次无法再创建作用域来解析服务。

正常释放会先排空已接收工作，再取消消费循环，不会通过取消正在执行的 Handler 来结束处理。如果下游操作长期不返回，
`DisposeAsync` 也可能持续等待。因此，下游超时应由 Handler 或下游客户端单独配置，不能依赖调用方取消或释放操作代替。

## 性能调优与压测

**不要只看高流量压测结果；日常流量下也应对比接入 RequestBatcher 前后的性能。** 在相同资源和下游配置下，
分别模拟日常、高峰及短时突发流量，保持接入前后的请求频率、突发情况、项数和数据分布一致，对比吞吐、端到端平均延迟及 P95/P99、
实际批大小、下游调用次数和资源开销。日常流量下合批机会可能较少，合批收益未必能抵消入队和调度的额外开销；
如果执行名额已被占满，还会产生排队等待。
高负载下的吞吐收益不能替代日常流量下的延迟验证。

**尤其是通过 `ExecuteAsync(request)` 每次提交一个请求项时，流量不高的情况下，相比直接调用下游，整体性能可能略有下降。**
多次单条提交仍可合并为一个 Handler 批次，但请求到达稀疏时，合批机会较少，等待执行名额期间也未必有多少新请求可以合批。
应根据实际流量评估这种提交方式。

### 让 Agent 协助制定初步配置

如果希望 AI Agent 帮你分析如何设置参数，可以先告诉它**你当前的流量、下游耗时和业务要求**。
尽量使用同一接口、同一时间段的数据，分别描述日常和高峰负载，并注明是单实例还是整个集群的数值。
这些信息可以帮助 Agent 给出**初步配置和压测方案**，随后根据实测结果调整参数。

| 现有信息 | 建议提供的内容 | 帮助判断什么 |
| --- | --- | --- |
| 入口 HTTP QPS | 单实例平均值、高峰值、短时间波动。 | 请求是否集中到达，有多少合批机会。 |
| 每个入口请求的项数 | 每次涉及多少商品或 ID，提供平均、P95 和最大值。 | 把 HTTP 调用量换算为实际请求项负载。 |
| 当前下游调用方式 | 每个入口请求调用几次下游、每次处理几项、串行还是并行。 | 当前能否批量处理，以及一次入口请求会产生多少下游并发调用。 |
| 下游 RT 和异常 | 平均、P95、P99，以及超时、错误、限流比例。 | 下游耗时、拖尾及是否已经饱和。 |
| 下游批量能力 | 单次允许的最大项数、报文大小，不同批大小下的 RT。 | 每次下游调用适合处理多少项，再选择 `BatchSize`。 |
| 入口端到端延迟 | 平均、P95、P99、业务延迟目标和可接受的额外等待。 | 最多能接受多长的排队时间，以及怎样评价接入后的收益。 |
| 部署和资源情况 | Pod 数、流量是否均衡、CPU、内存、GC、连接池占用与等待。 | 按实例估算负载，识别资源瓶颈。 |
| 重复请求和热点 | 同一短时间段内重复 ID 的比例、热点集中程度。 | 批内去重的潜在收益，以及是否值得测试按 Key 路由。 |

重复率应尽量反映可能进入同一批次的请求；全天重复率不能直接代表批内去重率。
还需说明业务是只读还是写入，是否要求顺序、是否允许去重，以及取消和失败如何处理；同时提供下游的 QPS 配额、
最大并发和连接池限制。

**最小输入：单实例日常及高峰 QPS、每次请求项数、当前下游调用方式、下游平均/P99 RT、批量接口限制、端到端延迟目标。**
缺失的数据直接标为未知，不要让 Agent 用猜测补齐。只有单项查询 RT 时，不能直接推断批量查询的 RT；
可以先补测几组批大小，再估算合并是否划算。

让 Agent 给出 `MaxConcurrency`、`BatchSize`、`MaxPendingRequests` 和 Partition 的配置建议，
同时列出依据、假设和需要压测验证的项目。**这些建议不是最优配置或性能保证**；接入后仍需比较吞吐、端到端 P95/P99、
实际批大小和下游工作量，再逐项调整参数。

如果希望 Agent 直接跑本地实验，可以把业务数据和[模拟 Handler 调参手册](scripts/mock-configuration/README.zh-CN.md)一起发给它。
手册里有可复制的提问。Agent 可以在模拟 Handler 里复现业务的拆批和下游调用方式，再用同一批输入比较直调和几组候选配置。

### Partition 实测：单条提交

**以下是单机、模拟下游耗时的测试，结果仅供参考；请结合自己的部署环境、请求分布和真实下游重新压测。**

压测环境：Apple M2 Max、macOS 27.0.1、.NET 10.0.0（Arm64），使用 BenchmarkDotNet 0.15.8；
下游耗时通过进程内异步延迟模拟。

两种提交 API 分成**两个独立实验**，各自在 `BatchSize = 64`、`MaxConcurrency = 4`、8 个生产者下比较
1 个与 4 个 Partition。图中只比较同一负载下的 Partition 配置；不同负载的请求数和下游耗时模型不同。
纵轴是**进程内 QPS**，按 Execute 调用次数统计。

这里的**一个请求指查询一个商品**，同一个商品可以对应多个请求。**一轮**指 8 个生产者集中提交各自的请求，
等全部响应返回后，再开始下一轮。图中的请求数是**每轮提交的总数**，商品分布也标在图中。
`ExecuteAsync(request)` 每次只提交一个请求，生产者连续发起调用后统一等待结果。
每次 Handler 最多处理 64 个请求，同时最多执行 4 个 Handler 批次。

![单条提交在一个与四个 Partition 下的吞吐](docs/assets/partition-submission-single.zh-CN.svg)

**Partition 数量从 1 个改为 4 个后**，少量集中提交的请求被分散到不同队列，更容易形成小批次。
每批仍需一次下游调用，并占用一个执行名额，因此处理同一轮请求需要更多次调用和等待。
**这类场景应优先保持单 Partition**，让已经排队的请求更容易合并。

请求充足且没有重复商品时，两种配置都能形成接近上限的批次，增加 Partition 没有显示出稳定收益。
重复商品请求较多时，按商品路由提高了批内去重机会；本次模型的下游耗时随去重后的商品数增加，
所以减少重复查询带来了收益。**选择多 Partition 前，应确认真实下游也能从这种局部性中获益。**

### Partition 实测：显式批量提交

**本组同样是单机模拟测试，仅供参考，请在自己的环境复测。**

`ExecuteAsync(requests)` 每次提交一个请求列表。每轮 96 个请求分为 8 次调用，每次提交 12 个请求；
每轮 4,096 个请求分为 128 次调用，每次提交 32 个请求。一次调用可能拆成多个 Handler 批次，
不同调用也可能合并到同一个 Handler 批次；Handler 每批最多 64 个请求的上限不变。
本实验只比较 1 个和 4 个 Partition，不与单条提交图横向比较。

![显式批量提交在一个与四个 Partition 下的吞吐](docs/assets/partition-submission-explicit.zh-CN.svg)

显式提交会批量入队，但不会固定 Handler 的批次边界。**Partition 数量从 1 个改为 4 个后，
少量请求仍会被拆散成更多 Handler 调用，所以“调用方已经分好组”并不能避免队列分区带来的小批次。**
已有请求列表时可以使用显式批量提交，Partition 数量仍应按实际合并效果选择。

大量无重复请求下，更多 Partition 没有带来稳定的耗时收益，分配反而增加。
重复商品场景的收益来自下游重复查询减少，同时仍保持了接近上限的 Handler 批次。
因此应**同时观察实际批大小、下游查询量和分配**，不能只看提交列表大小或分区数量。

无重复负载模拟每次下游批量调用固定 12 ms；重复 Key 负载使用 128 个商品 ID，
耗时模型为 `8 + ceil(当前 Handler 批次去重后项数 / 8)` ms，因此查询项数减少会缩短模拟 RT。
这一收益取决于数据分布和下游行为，相同 Key 的请求仍可能分散到不同批次。
**默认从 1 个 Partition 开始，谨慎增加 Partition；只有实测收益超过小批次和路由开销时再采用。**
调用方已经持有列表时可以显式批量提交，但不因此需要更多 Partition；两种 API 都只合并同一 Partition 中当前可用的请求。

请求项 QPS、Handler 批次 QPS、分配、置信区间、正确性校验和局限见[完整评估](docs/evaluations/partition-submissions/README.md)。
图中展示均值，耗时的不确定性在报告中单独列出。

### 用利特尔法则（Little’s Law）估算 `MaxConcurrency`

以查询为例，假设一个 Handler 批次对应一次下游批量查询，且 Handler 的其他耗时可忽略。
此时可使用**下游批量调用 QPS** 和平均响应时间（RT，单位为秒）估算：

```text
平均并发调用数 = 批量调用 QPS × RT
单 Pod MaxConcurrency ≈ ceil(平均并发调用数 / Pod 数量 × 安全系数)
```

已有功能可以取监控数据，新功能可以先用预期值或压测结果；QPS 和 RT 必须来自同一种操作、同一组配置。
上线后再用实际指标校准。

区分 Execute 调用 QPS、请求项 QPS 和 Handler 批次 QPS。一次显式提交可以包含多项，也可能拆成多个 Handler 批次。
持续有积压时，可以用 `MaxConcurrency / Handler 平均耗时（秒）` 粗估 Handler 批次处理能力；
请求项处理能力还要乘以**实际平均批大小**。估算时使用实际批大小，而不是配置的 `BatchSize`。
需要留出余量，并验证下游能持续承受该负载。

例如，6 个活跃 Pod 的下游批量查询合计为 1,920 QPS，平均 RT 为 50 ms，
对应的平均并发调用数约为 `1,920 × 0.050 = 96`。流量均匀分配时，每 Pod 平均约 `96 / 6 = 16` 个并发调用。

**16 是平均负载的估算值，不是直接推荐的并发上限。** 设置 `MaxConcurrency` 时，应结合流量波动、下游限流和连接池容量留出余量，
并通过压测确认延迟和吞吐是否满足要求。

### 联合调整 `BatchSize`、Partition 和 `MaxConcurrency`

沿用上例，原来每次批量查询 20 个不同商品，合计 `1,920 × 20 = 38,400` 个请求项/秒，跨调用可能重复。
可以试验 `BatchSize = 80`：假设一次拉到 80 项，Handler 按商品去重后剩 60 个，再按每次 30 个商品并行查询，
等待两次查询完成后，为全部 80 项回填结果。

![80 项去重、拆分查询与结果回填](docs/assets/request-batcher-batch-fanout.zh-CN.svg)

**合并让不同提交共享一次去重机会；拆分让下游每次仍只处理较小的批量。** 两者的大小可以分别选择：
`BatchSize` 限制去重前的请求项数，下游每次查询多少个商品由 Handler 控制。

按上述假设，Handler 每秒处理 `38,400 / 80 = 480` 批，下游执行 `480 × 2 = 960` 次查询，共查询
`960 × 30 = 28,800` 个商品项。与原来相比，**调用次数减少 50%，查询商品项数减少 25%**，所有请求仍得到结果。

![合并前后的调用量、查询项数与 RT 对比](docs/assets/request-batcher-batch-sizing.zh-CN.svg)

图中假设下游平均 RT 从 50 ms 增至 55 ms，**这是估算示例，不是压测结果**。更少的调用和重复查询是潜在收益，
更长的 RT 是代价；是否值得，还要比较端到端延迟和实际资源消耗。

`BatchSize = 80` 不保证每批有 80 项，也不保证去重后只剩 60 个商品。Handler 应按去重后的实际数量拆分，
例如完全没有重复时，需要查询 `30 + 30 + 20` 三批。请求只在同一 Pod、同一 Partition 的当前队列中合并，**不会额外等待凑满**。
Partition 数量和消费速度都会影响合并效果，应从较少的 Partition 开始压测。

### 拆分调用时，分别估算两层并发

**`MaxConcurrency` 只限制 Batcher 同时执行的 Handler 批次数，不直接限制 Handler 内部的下游调用并发。**
通常可以从 `MaxConcurrency = 2` 开始，根据实测吞吐和延迟调整；将 `BatchSize` 设为期望每次下游批量调用项数
`S` 的 `3–10` 倍，作为另一组调优起点。这些范围是待验证的配置思路，不是实测最优值。

Handler 内先按业务需要去重，再按每组最多 `S` 项拆分并行查询，等待全部查询完成后，为每个原始请求回填结果。
若去重后有 `U` 项，就产生 `ceil(U / S)` 个子调用：请求少时调用少，不等待凑满；积压较多时，一个 Handler 可以并行处理
更多小批次。**这样即使 Handler 并发保持较低，下游调用数也能随实际批大小变化，为不同流量提供弹性。**

**以 `MaxConcurrency = 2` 为例：最多同时执行 2 个 Handler 批次，每批内部还可以并行调用下游。**
假设持续有请求可合批，每个 Handler 实际收到 120 个请求且没有重复商品。
每批按 `Chunk(30)` 拆成 4 次查询并行执行，`Task.WhenAll` 等待最慢的一次完成；两个批次合计最多有 **8 次下游调用并发执行**。
假设下游能承受这 8 次并发查询，且每次仍约 20 ms，忽略调度、去重和回填等其他开销，两个执行名额持续满载时，
理想吞吐约为 **`2 ÷ 0.02 秒 × 120 项/批 = 12,000 项/秒`**。

下图展示其中一个 Handler 批次的内部流程。任意批次完成就释放自己的名额，后续批次不必等两个批次都结束。

![MaxConcurrency 为 2，每个 Handler 批次拆成四次并行下游查询](docs/assets/request-batcher-single-slot-fanout.zh-CN.svg)

这是持续有请求可合批时的理想估算，不是实测结果。一般可用
`请求项吞吐 ≈ MaxConcurrency × 实际平均批大小 ÷ Handler 平均耗时（秒）` 估算；
应使用实际批大小和完整 Handler 耗时，不能把配置的 `BatchSize` 当作每批实际数量。
如果吞吐不足或排队延迟超过目标，再逐步提高 `MaxConcurrency`，同时观察下游是否已成为瓶颈。

具体可以按 **`Distinct → Chunk → 发起异步查询 → Task.WhenAll → 回填响应`** 实现。
下面复用[带返回值批处理](#带返回值批处理)中的 `PriceQuery`、`PriceQuote` 和 `IPriceStore`，
将 Handler 替换为 `ChunkedPriceQueryHandler`；每次下游查询最多包含 30 个不同的商品：

```csharp
public sealed class ChunkedPriceQueryHandler(IPriceStore store)
    : IRequestBatchHandler<PriceQuery, PriceQuote?>
{
    public async ValueTask HandleAsync(
        IReadOnlyList<RequestBatchEntry<PriceQuery, PriceQuote?>> entries,
        CancellationToken cancellationToken = default)
    {
        const int downstreamBatchSize = 30;
        var ids = entries
            .Select(entry => entry.Request.ProductId)
            .Distinct()
            .ToArray();

        IEnumerable<PriceQuote> prices;
        if (ids.Length <= downstreamBatchSize)
        {
            prices = await store.FindAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var queries = ids
                .Chunk(downstreamBatchSize)
                .Select(async chunk => await store.FindAsync(chunk, cancellationToken).ConfigureAwait(false))
                .ToArray();
            var results = await Task.WhenAll(queries).ConfigureAwait(false);
            prices = results.SelectMany(rows => rows);
        }

        var pricesById = prices.ToDictionary(row => row.ProductId);
        entries.SetResponses(request => pricesById.GetValueOrDefault(request.ProductId));
    }
}
```

**先判断去重后的数量：不超过 30 项就直接查询一次，超过时才使用 `Chunk(30)` 和 `Task.WhenAll`。**
这样单次调用就能处理完的批次无需创建分块数组、查询 Task 数组或额外的 `WhenAll` 等待。
判断的是实际要查询的商品数，不是原始请求数；例如 120 个请求去重后只有 20 个商品，也只需一次查询。

`Chunk(30)` 只拆分当前已有的 ID，不等待凑满。拆批分支中的 `ToArray()` 枚举查询并发起各个异步调用，
`Task.WhenAll` 等待它们全部结束；**它不会自动限制并发，也不需要再用 `Task.Run` 包装异步 I/O**。
所有查询成功后，按商品 ID 回填每个原始请求，重复请求同样得到响应，未找到的商品显式返回 `null`。
任一查询失败时，Handler 会在所有已发起查询结束后失败，整个 Handler 批次失败。

这里要求 `IPriceStore` 支持并发调用；例如不能让这些查询并发使用同一个 EF Core `DbContext`，
应由存储实现为每个查询提供独立的上下文或连接。

如果每个小批只发起一次下游调用，且小批全部并行执行，单个 Batcher 的下游并发上界为
`MaxConcurrency × ceil(BatchSize / S)`；这不是 QPS 限制。需要严格控制下游压力时，应设置跨 Handler 共享的并发或速率限制，
并合计多个 Batcher、多个 Pod 的调用量。

回到前面的商品查询示例，Handler 批次 QPS 为 480。估算其并发时，应使用整个 Handler 的平均耗时，
包括等待所有子查询、结果回填和作用域释放，而不是单次下游 RT：

```text
单 Pod MaxConcurrency ≈ ceil(Handler 批次 QPS × Handler 平均耗时 / Pod 数量 × 安全系数)
```

还要按最坏拆分数量检查下游并发。以 `MaxConcurrency = 4` 为例，80 项最多拆成三次并行查询，
同一个 Batcher 就可能同时执行 `4 × 3 = 12` 次下游调用；多个 Pod 还需合计。

![Handler 并发与下游调用并发的区别](docs/assets/request-batcher-fanout-concurrency.zh-CN.svg)

这个 4 只用于说明并发关系，不是上例的推荐配置。若需要严格限制下游调用数，应在 Handler 中为子查询设置共享的并发限制。

### 用压测验证合并与去重收益

以原来每次批量查询 20 个商品为基线，保持请求数据、到达速率、重复比例、热点分布及下游资源限制一致，
覆盖低流量、正常流量和请求短时间大量到达的情况，重点比较：

- **工作量**：实际每批项数、去重后商品数、下游调用次数和查询总项数（跨批重复查询仍计数）。
- **延迟与吞吐**：下游及 Handler 平均 RT、调用方端到端 P95/P99、排队时间、吞吐量及错误和限流情况。
- **资源开销**：应用和下游的 CPU、内存分配、连接池占用。

![配置、压测与重新估算并发的循环](docs/assets/request-batcher-sizing-feedback.zh-CN.svg)

每轮调整后，用实测的 Handler 批次 QPS 和耗时重新估算并发，再复测合并效果。
**目标是减少下游工作量，同时满足延迟和资源要求**，不以批次越大或下游 QPS 越低为唯一标准。

`MaxPendingRequests` 控制队列容量，可按 `单个批处理服务的请求项数/秒 × 可接受排队时间` 估算，
再用短时间大量到达的请求验证接收延迟和内存占用。

## 可观测性

### OpenTelemetry 集成

核心 [`RequestBatcher`](https://www.nuget.org/packages/RequestBatcher) 包通过 .NET 内置 API 提供名为
`RequestBatcher` 的 ActivitySource 和 Meter，不依赖 OpenTelemetry。可选的
[`RequestBatcher.OpenTelemetry`](https://www.nuget.org/packages/RequestBatcher.OpenTelemetry) 包提供注册扩展，
并根据请求提交的采样结果决定 Handler 批次是否采样。两个包独立维护版本号。

安装集成包，以及应用需要的 Hosting、Instrument 和 Exporter 包：

```bash
dotnet add package RequestBatcher
dotnet add package RequestBatcher.OpenTelemetry
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Instrumentation.AspNetCore
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

在应用现有的 OpenTelemetry Provider 中注册 Tracing 和 Metrics：

```csharp
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddRequestBatcherInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddRequestBatcherInstrumentation()
        .AddOtlpExporter());
```

仅安装包不会自动开始采集；需要在使用的 Provider 中注册对应扩展。

### 链路追踪

| Span | 关注内容 |
| --- | --- |
| `RequestBatcher.Execute` | 一次 `ExecuteAsync` 提交，有调用方当前的 Span 时作为它的子 Span，否则自身为根 Span。耗时包含容量等待、排队、Handler 处理和结果完成。 |
| `RequestBatcher.Handle` | 一次 Handler 批次，是独立链路的根 Span；Handler 内通过 Instrument 采集的数据库和 HTTP 调用显示为它的子 Span。 |

查看链路时，从 `Execute` 沿 Link 跳转到实际处理其请求的 `Handle`。一次提交可以跨多个 Handler 批次，
一个 Handler 批次也可以合并多次提交的请求。Link 用于在这些链路之间跳转，不会改变 Span 的父子关系，也不保证执行顺序。

Named RequestBatcher 会在操作名后追加注册名称，例如 `RequestBatcher.Execute pricing-queries` 和
`RequestBatcher.Handle pricing-queries`。过滤和查看 Span 时，可以关注这些属性：

- `requestbatcher.name`：配置的 Batcher 名称，未配置时省略。
- `requestbatcher.request.type`：公开请求类型的短名，例如 `Int32`，不含命名空间。
- `requestbatcher.submission.size`：本次 `Execute` 调用提交的请求数，单条为 `1`，集合为实际条数，空集合为 `0`。
  数值和记录时机与同名 Metric 一致。调用因提前取消、Batcher 已停止或集合枚举失败而在提交前结束时，不记录该属性。
- `requestbatcher.batch.size`：一个 Handler 批次中的请求数。
- `requestbatcher.batch.submission.count`：该 Handler 批次合并了多少次不同的 `ExecuteAsync` 提交。
  同一次提交的多项请求，在每个批次中只计一次。

Handler 不会继承调用方的 HTTP Span、日志 Scope、Baggage 或其他 `AsyncLocal` 值。
处理所需的业务数据应通过请求显式传递，详见 [Handler 的 ExecutionContext](#handler-的-executioncontext)。Handler 内创建的 Span
会正常关联到当前批次 Span。

![RequestBatcher 可观测性模型](docs/diagrams/observability.zh-CN.svg)

#### 采样

注册 Tracing 扩展后，应用的 Sampler 决定每个 `Execute` Span 是否采样。
集成包检查当前 Handler 批次中各请求对应的 `Execute` Span，决定 `Handle` 是否采样：

| 当前批次对应的 Execute Span | Handle 采样行为 |
| --- | --- |
| 至少一个已采样 | 采样该 Handler 批次。 |
| 全部未采样 | 不采样该 Handler 批次。 |

![安装 RequestBatcher OpenTelemetry 集成后的采样规则](docs/diagrams/tracing-sampling.zh-CN.svg)

Handler 内数据库和 HTTP 子 Span 仍使用应用的 Sampler。`ParentBasedSampler` 表示子 Span 跟随父 Span 的采样决定，
没有父 Span 时使用指定的根采样器。例如 `ParentBasedSampler(new AlwaysOnSampler())` 会采样根 Span，
子 Span 则跟随父级。集成包对独立的 `Handle` 根 Span 使用上表中的规则。

也可以选择不安装集成包，直接注册 `AddSource("RequestBatcher")`。此时应用的 Sampler 会独立决定 `Handle`
是否采样，因此即使 `Execute` 已采样，对应的 Handler 处理链路仍可能缺失。采样、导出及 Link 数量限制也可能导致
关联不完整；大批次需要保留更多关联时，应调整 SDK 的 Span Link 数量上限。0% 采样不等于完全关闭 Instrument。

详细采样流程图、上下文与 Link 的实现，以及性能评估，见[可观测性设计](docs/observability-design.md)。

### Metrics

只采集 Metrics 时，可不安装集成包，直接注册 Meter：

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter("RequestBatcher"));
```

也可以安装 [`RequestBatcher.OpenTelemetry`](https://www.nuget.org/packages/RequestBatcher.OpenTelemetry)，
使用前面示例中的 `AddRequestBatcherInstrumentation()` 扩展。两种方式下，核心包都会根据同一服务集合中最大的 `BatchSize`，
为记录请求数量的 Histogram 提供建议桶边界（Advice）；应用通过 `AddView` 设置的边界优先。

**通过 `MeterListener` 或基于它的采集库接入时，请确认采集端是否采用这些建议桶边界。** Listener 接收的是原始测量值，
不会自动按 Advice 分桶；如果采集端未采用 Advice，需要在采集端显式配置。请求数量和耗时应分别选择合适的边界，
耗时指标的单位为 `ms`。默认分桶若不适合实际数据，可能影响 P95/P99 的估算精度。读取 Advice 的示例见
[Metrics 指南](docs/metrics.zh-CN.md#meterlistener)。

| 指标名称 | 类型 | 单位 | 含义 |
| --- | --- | --- | --- |
| `requestbatcher.submission.size` | `Histogram<long>` | `{request}` | 每次提交所含的请求项数，在参数、取消和运行状态检查通过后记录；随后因容量不足而失败的提交也计入。 |
| `requestbatcher.batch.size` | `Histogram<long>` | `{request}` | 每个已完成 Handler 批次的请求数，包含失败尝试；分发前取消的请求不计。 |
| `requestbatcher.handle.duration` | `Histogram<double>` | `ms` | Handler 批次耗时，包含 Handler 作用域释放。 |
| `requestbatcher.execute.duration` | `Histogram<double>` | `ms` | 每次公开 `ExecuteAsync` 调用的端到端耗时，包含容量等待、排队、所有 Handler 批次及响应组装。 |
| `requestbatcher.backlog` | `ObservableGauge<long>` | `{request}` | 已入队、尚未拉取的请求项数近似值，不包含等待入队或正在处理的请求。 |

这些 Histogram 可用于查看数量和耗时分布，并计算平均值与处理速率。更多用法见 [Metrics 指南](docs/metrics.zh-CN.md)。

### Logs

内置日志通过应用现有的 `Microsoft.Extensions.Logging` 管道输出，无需安装 OpenTelemetry 集成包。
日志类别前缀为 `RequestBatcher.RequestBatchCoordinator`；可以在 `appsettings.json` 中用 `RequestBatcher` 前缀统一调整级别：

```json
{
  "Logging": {
    "LogLevel": {
      "RequestBatcher": "Warning"
    }
  }
}
```

该配置保留 Warning 及以上级别；Debug 可查看启动和停止日志，Trace 还会记录每批处理的开始与完成。
Handler 失败日志包含原始异常，库本身不会记录请求内容。

Handler 处理失败时，结构化日志包含 `BatcherName`；未命名的 Batcher 显示为 `(unnamed)`，
这与显式命名为 `(unnamed)` 的 Batcher 无法从该字段区分。

`RelatedTraceIds` 记录参与该失败批次的
`ExecuteAsync` 提交所关联的 Trace ID，来自 `Execute` Span，或未创建该 Span 时来自提交时调用方的当前
Span。如果调用方日志也记录了相同的 Trace ID，可以用它查找相关日志；它不是独立的 `Handle` Trace ID。

多个提交可能属于同一条 Trace，因此日志会去重并以逗号分隔。没有可用的提交追踪上下文时不输出该字段；
列表不依赖 `Handle` Span 的链接或采样结果，大批次可能产生较长的日志。

## 示例应用

[持续读取场景的可观测性示例](samples/RequestBatcher.Observability/README.md)通过 Docker Compose 启动 Cart、Pricing 两个 Web API、C# 流量生成器、
PostgreSQL 和 Grafana OTel LGTM。生成器并发提交含 2 到 10 条商品的购物车报价，展示调用总耗时、`Handle` 指向本批次 `Execute` 的 Link、
`Execute` 指向处理它的 `Handle` 的 Link，以及下游数据库 Span。

[PostgreSQL Web API 示例](samples/RequestBatcher.Deduplication)包含三个价格操作：

- `POST /prices` 使用未命名的 `IRequestBatcher<PriceUpdate>`，提交完整的结构化 `PriceUpdate` 并写入价格。
- `GET /prices/{productId}` 在 Endpoint 参数上使用 `[FromKeyedServices("price")]` 注入命名的
  `IRequestBatcher<int, decimal?>`，返回单个价格；商品不存在时返回 `404`。
- `POST /prices/query` 使用同一个命名 Batcher 接收 JSON `int[]`，按输入顺序返回可空价格，保留重复 ID，缺失
  商品返回 `null`。

例如先写入商品 `101` 的价格 `17.90`，并假设 `102` 和 `999` 不存在，提交 `[101, 102, 101, 999]` 会返回
`[17.90, null, 17.90, null]`。列表提交仍可能拆成多个 Handler 批次，去重只发生在每个批次内；详见
[示例 README](samples/RequestBatcher.Deduplication/README.md)中的 Docker 启动和 curl 步骤。

[独立的委托版 PostgreSQL 示例](samples/RequestBatcher.Delegates)通过 `AddDelegateRequestBatcher` 注册价格写入与
查询，在 `POST /prices` 和 `POST /prices/query` 的调用处直接传入静态 Lambda。查询管线名为 `"price"`，接受
`int` ID、返回 `decimal?`；委托从每个批次的 Scope 注入 Keyed Scoped `PriceStore`，注册时不指定 Handler 生命周期。
原示例继续展示 Handler 类的写法。委托版使用独立的 HTTP 和数据库端口，启动及 curl 步骤见其
[README](samples/RequestBatcher.Delegates/README.md)。

维护者可按[发布流程](docs/package-release-design.md)独立发布两个包。

## 许可证

RequestBatcher 采用 [MIT License](LICENSE)。
