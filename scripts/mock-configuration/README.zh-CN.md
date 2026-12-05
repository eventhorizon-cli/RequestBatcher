# 用模拟 Handler 比较 RequestBatcher 配置

[English](README.md)

如果希望减少下游调用，又担心调用方等得太久，可以用同一批输入跑两条路径。直调时，每次提交单独交给模拟 Handler；接入 RequestBatcher 后，多个提交可以共用一个 Handler 批次。两条路径使用相同的拆批和下游耗时逻辑。每组配置都在独立的 .NET 10 进程中运行。

## 跑一组对照

在仓库根目录运行：

```bash
dotnet run --configuration Release --file scripts/mock-configuration/CompareMockConfigurations.cs -- \
  --profile scripts/mock-configuration/example.json --rate 100 \
  --concurrencies 2,4,8 --batch-size 120 --downstream-batch-size 60
```

这里的数值仅用于演示。可以换成业务的单实例提交速率、想比较的 Handler 并发数，以及每次下游调用能处理的项数。脚本会打印输出目录，其中有汇总 CSV、每次运行的 JSON 和逐次提交的耗时。测量时长、随机种子等选项见 `--help`。

## 按业务调整模拟方式

可以先跑一遍当前配置，对照线上每次提交的项数、下游耗时和实际批大小。如果差距很大，先找出模拟里遗漏的行为，再比较候选参数。

- **提交速率。** `--rate` 的单位是每秒提交次数。如果每个入口请求都提交一次，可以用单实例 RPM 除以 60。如果只有部分请求走这条路径，就用实测的提交速率。脚本每次通过集合重载提交一项或多项。
- **每次提交多少项，下游一次调用花多久。** 复制[示例配置](example.json)，把每次提交的项数填进 `submissionSizes`，单次下游调用的毫秒数填进 `downstreamDelaysMs`。脚本从两个数组分别有放回抽样，同一个值出现得越多，被抽中的概率就越高。手头只有平均值和 P95 时，可以写下对分布的假设，再换一种可能的长尾分布，看配置选择是否随之改变。
- **流量如何到达。** `burstPeriodMs` 和 `burstActiveMs` 都填 0，提交就会均匀到达。分别填 1000 和 250，表示每秒的提交集中在前 250 ms。可以按观测到的突发时长填写，也可以把它作为假设单独测试。比较突发流量时，可以让测量覆盖多个完整周期。只需要固定项数和固定耗时时，省略 `--profile`，使用 `--submission-size` 和 `--delay-ms`。
- **Handler 怎样调用下游。** 直调和批处理共用 [MockBatchHandler.cs](Model/MockBatchHandler.cs)。默认的 `ExecuteAsync` 把请求项拆成小批，并行调用 `query(chunk)`，等全部返回。业务若是串行调用，可以改为逐批等待。`SimulateCallAsync` 能拿到本次调用的项数、开始时的下游并发数和抽到的耗时。例如，大批查询明显更慢时，可以按项数使用各自的实测耗时。改完模拟逻辑后，直调和批处理都用它重跑。
- **适用范围。** 示例使用单分区，队列满时等待，每个请求项都有唯一 ID。脚本检查响应值、顺序、每项是否恰好处理一次，以及最终能否排空。如果缓存、重复业务键、连接池或重试影响结果，可以按实际行为扩展。模拟重复键时，每个提交项仍应有独立标识，用于核对响应；下游实际查询的次数另行统计。

## 怎么看结果

在相同种子、提交速率、流量分布和子批大小下比较直调和批处理。脚本会校验两条路径收到的提交项数序列一致。提交耗时覆盖入队等待、队列等待、Handler 执行和响应完成。如果业务关心调用方比下游多花多少时间，可以把同一行的 `submission_p95_difference_vs_child_ms` 与业务容许的额外耗时比较。`submission_p95_difference_vs_direct_ms` 则对比本组与直调的提交 P95。要了解入队和调度花了多久，可以看提交开始到首个 Handler 开始的 `first_handle_wait_p95_ms`。同一次提交如果跨多个 Handler 批次，还要等后续批次完成。

下游调用节省比例按 `1 − 批处理的下游调用数 / 直调的下游调用数` 计算。比较时可以把调用方 P95、节省比例和下游峰值并发放在一起看：某组配置可能减少调用总数，却会让更多调用在同一时刻涌向下游。短时实验还可以看发送端与计划时间的偏差、最后一次提交后的排空时间，以及更换种子后结果是否一致。想比较批大小、子批大小或队列容量时，可以改相应参数再跑一组，挑出值得用真实下游验证的候选配置。

## 可以直接发给 Agent 的提问

> 请根据我的单实例流量、每次提交的项数、Handler 调用下游的方式和延迟目标，参考仓库里的 `scripts/mock-configuration/README.zh-CN.md` 做本地对照实验。说明哪些输入来自实测，哪些是假设。选择适合这个业务的候选参数，比较调用方 P95、相对直调节省的下游调用数和下游峰值并发。结合这些取舍，说明哪些配置值得在线上小流量验证，以及哪些缺失的数据可能改变判断。

## 只跑一组配置

比较脚本用 [MeasurePacedBatchFanout.cs](MeasurePacedBatchFanout.cs) 运行每组配置。也可以单独运行它。例如，每秒提交 500 次、每次固定提交 20 项的实验可以这样跑：

```bash
dotnet run --no-cache --configuration Release --file scripts/mock-configuration/MeasurePacedBatchFanout.cs -- \
  --mode batcher --rate 500 --submission-size 20 --batch-size 120 --concurrency 2 \
  --downstream-batch-size 30 --delay-ms 20 --pending-capacity 65536 \
  --seconds 20 --warmup-seconds 3 --output /tmp/paced-fanout/custom.json
```

将模式改为 `--mode direct`，并为直调基线选择另一个输出文件，例如 `--output /tmp/paced-fanout/direct.json`。直调时每次提交独立处理，没有共享的并发名额或队列。JSON 记录运行时、配置和延迟分布，同名的 `.samples.csv` 记录每次提交的计划时间、实际时间和完成时间。每个阶段最多支持 50 万次提交、1,000 万项请求，流量发送结束后最多再等 120 秒，让已提交的工作完成。
