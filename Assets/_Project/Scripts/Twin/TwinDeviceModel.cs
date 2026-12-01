using System;
using System.Collections.Generic;
using UnityEngine;

namespace SchoolTwin.Twin
{
    /// <summary>设备属性的值类型。只用于「怎么显示 / 怎么校验」，不参与回读比对。</summary>
    public enum TwinPropertyKind
    {
        Bool = 0,
        Int = 1,
        Float = 2,
    }

    /// <summary>
    /// 设备的一个**可读属性**（对齐 W3C WoT Thing Description 的 properties）。
    ///
    /// 【为什么叫属性而不叫指标】指标（TwinMetricDefinition）是「数据链路上的一个数值」，
    /// 属性是「设备对外的能力描述」。两者常常一一对应，但语义不同：
    /// 指标关心阈值和量程，属性关心「它是不是开关量、能不能写」。
    /// 现在两者用 Metric 字段关联起来（属性 → 指标名）。
    /// </summary>
    [Serializable]
    public class TwinPropertyDefinition
    {
        [Tooltip("属性名，如 Switch / SetTemp")]
        public string Name = "Switch";

        [Tooltip("对应的指标名。留空 = 与 Name 相同。数据链路上回读时按这个键取值")]
        public string Metric = "";

        public TwinPropertyKind Kind = TwinPropertyKind.Bool;

        [Tooltip("恒为 false —— 状态只能由设备上报，不许由命令回写。见 ForceReadOnly()")]
        public bool Writable = false;

        public string Unit = "";
        public float Min = 0f;
        public float Max = 1f;

        public string MetricName
        {
            get { return string.IsNullOrEmpty(Metric) ? Name : Metric; }
        }
    }

    /// <summary>
    /// 设备的一个**动作**（对齐 WoT 的 actions）。
    ///
    /// 【Expect* 这几项是干什么的】
    /// 命令发出去之后，怎么判断它真的生效了？唯一可信的答案是「回到数据链路上读状态位」。
    /// 所以每个动作都要声明：读哪个指标（ExpectMetric）、什么范围算「到位」。
    ///   · 开关量（SetPower/SetOpen）：按 On/Off 给两个区间，因为「开」对应的是
    ///     功率从 0 变成几十瓦，不是一个精确值；
    ///   · 连续量（SetTemperature/SetValve）：给一个容差。
    /// **没有 ExpectMetric 的动作不许下发** —— 否则就只能靠 ack 说「成功了」，
    /// 而那正是本项目最想避免的「点了就绿」。
    /// </summary>
    [Serializable]
    public class TwinActionDefinition
    {
        [Tooltip("动作名，与协议里的 Action 一致，如 SetPower")]
        public string Name = "SetPower";

        public float Min = 0f;
        public float Max = 1f;
        public float Step = 1f;

        [Tooltip("true = 开关/枚举量（按 On/Off 区间判），false = 连续量（按容差判）")]
        public bool Discrete = true;

        [Tooltip("回读比对用的指标名。留空 = 该动作无法确认，禁止下发")]
        public string ExpectMetric = "Power";

        [Tooltip("连续量的容差：回读值落在 [value-tol, value+tol] 内算到位")]
        public float ExpectTolerance = 0.1f;

        public float ExpectOnMin = 1f;
        public float ExpectOnMax = 1f;
        public float ExpectOffMin = 0f;
        public float ExpectOffMax = 0f;
    }

    /// <summary>
    /// 设备模型：一个点位「能读什么、能做什么、和谁有关系」。
    ///
    /// 刻意不引入 RDF/OWL —— 我们只需要「这个设备有什么能力」这一个事实，
    /// 一个可序列化的类就够，而且能直接在 Inspector 里看。
    /// </summary>
    [Serializable]
    public class TwinDeviceModel
    {
        [Tooltip("设备类型，与 TwinPointDefinition.Category 一致")]
        public string Type = "";

        [Tooltip("relations.locatedIn —— 它在哪个空间里")]
        public string LocatedIn = "";

        [Tooltip("relations.poweredBy —— 它挂在哪条回路上（P15 断电的前提，现在只写不用）")]
        public string PoweredBy = "";

        public List<TwinPropertyDefinition> Properties = new List<TwinPropertyDefinition>();
        public List<TwinActionDefinition> Actions = new List<TwinActionDefinition>();

        [Tooltip("events —— 设备主动上报的事件名（P12 只声明不使用）")]
        public List<string> Events = new List<string>();

        public bool CanCommand
        {
            get { return Actions != null && Actions.Count > 0; }
        }

        public TwinActionDefinition FindAction(string name)
        {
            if (Actions == null || string.IsNullOrEmpty(name)) return null;
            for (int i = 0; i < Actions.Count; i++)
            {
                TwinActionDefinition a = Actions[i];
                if (a != null && string.Equals(a.Name, name, StringComparison.Ordinal)) return a;
            }
            return null;
        }

        /// <summary>
        /// 主开关动作 —— 这个设备「开 / 关」对应的那一个动作。
        ///
        /// 【为什么不能继续写死 SetPower】
        /// 门只有 SetOpen 一个动作。界面上那颗「开」按钮如果一律发 SetPower，
        /// 门点下去会被命令中心以「不支持」拒掉（`TrySend` 里 `FindAction` 返回 null），
        /// 而界面上只表现为闪一下红字 —— 看不出是动作名不对，看起来像"门的控制没做"。
        ///
        /// 判据用 `Discrete`（开关量），不用动作名：新增一个只有 SetOpen / SetMode 的
        /// 设备类型时，按钮会自动跟着走，不需要再改界面代码。
        /// 暖气（只有 SetValve，连续量）返回 null —— 与改动前「找不到 SetPower 就不给按钮」一致。
        /// </summary>
        public TwinActionDefinition PrimarySwitchAction
        {
            get
            {
                if (Actions == null) return null;
                for (int i = 0; i < Actions.Count; i++)
                {
                    TwinActionDefinition a = Actions[i];
                    if (a != null && a.Discrete) return a;
                }
                return null;
            }
        }

        public TwinPropertyDefinition FindProperty(string metricName)
        {
            if (Properties == null || string.IsNullOrEmpty(metricName)) return null;
            for (int i = 0; i < Properties.Count; i++)
            {
                TwinPropertyDefinition p = Properties[i];
                if (p != null && string.Equals(p.MetricName, metricName, StringComparison.Ordinal)) return p;
            }
            return null;
        }
    }

    /// <summary>
    /// 设备模型工厂 + 回读判据。
    ///
    /// 全部表驱动：新增一个设备类型 = 加一个 case，不改任何业务代码。
    /// 数值区间是照着 TwinCatalog_Mock.asset 里现有指标的量程写的（Power 0~120W / 0~3.5kW 等），
    /// 改量程时这里要一起看。
    /// </summary>
    public static class TwinDeviceModels
    {
        /// <summary>按 Category 派生设备模型。未知类型 = 只读（没有动作）。</summary>
        public static TwinDeviceModel For(string category, string zone, string twinId)
        {
            TwinDeviceModel m = new TwinDeviceModel();
            m.Type = category ?? "";
            m.LocatedIn = zone ?? "";
            m.PoweredBy = string.IsNullOrEmpty(zone) ? "" : "Circuit-" + zone;

            switch (category)
            {
                case "Light":
                    // 【D5 同批 · Kind 修正】原来写 `Bool`，但 `Brightness` 是 0~100 的浮点，
                    // `Power` 更是 0~120 的连续瓦数。`Bool` 的语义是"只有 0/1 两态"，
                    // 用在功率上是纯粹的类型错标。
                    //
                    // 目前无人读 `Kind`（全项目 grep 确认），所以这不是在修一个正在发作的
                    // bug，而是拆一颗地雷：将来谁按 `Kind == Bool` 去渲染"开/关"两态开关，
                    // 就会把 68W 的读数画成一个二值指示灯。
                    AddProperty(m, "Power", "Power", TwinPropertyKind.Float, "W", 0f, 120f);
                    // 开灯 → 功率 42W（量程 0~120，警告线 110）；关灯 → 0W（警告线是 0，不误报）
                    AddAction(m, "SetPower", true, "Power", 0f, 1f, 1f, 25f, 70f, 0f, 0.6f);
                    m.Events.Add("LampFail");
                    break;

                case "AC":
                    AddProperty(m, "SetTemp", "SetTemp", TwinPropertyKind.Float, "°C", 16f, 30f);
                    // 【D5 同批 · Kind 修正】同 Light：0~3.5 的连续 kW 读数不是开关量。
                    // 而且这个 `Unit = kW` 正是 D5 那个 1000 倍错误的源头标注 ——
                    // 标注本身是对的（空调确实以 kW 计量），错的是读的人没换算。
                    AddProperty(m, "Power", "Power", TwinPropertyKind.Float, "kW", 0f, 3.5f);
                    // 开空调 → 1.2kW；关 → 0kW
                    AddAction(m, "SetPower", true, "Power", 0f, 1f, 1f, 0.5f, 2.2f, 0f, 0.06f);
                    AddAction(m, "SetTemperature", false, "SetTemp", 16f, 30f, 1f, 0f, 0f, 0f, 0f);
                    m.Actions[1].ExpectTolerance = 0.12f;
                    m.Events.Add("OverTemp");
                    m.Events.Add("FilterDue");
                    break;

                case "Heat":
                    AddProperty(m, "ValveOpen", "ValveOpen", TwinPropertyKind.Float, "%", 0f, 100f);
                    AddAction(m, "SetValve", false, "ValveOpen", 0f, 100f, 10f, 0f, 0f, 0f, 0f);
                    m.Actions[0].ExpectTolerance = 0.6f;
                    break;

                case "Dispenser":
                    // 【P59 · 2026-11-20】饮水机设备模型 —— 交互驱动器（TwinWaterMenuDriver）
                    // 的「电源 开关」走命令链路，拒绝链按这里的动作表校验；没有这张表，
                    // SetPower 会被「动作不存在」拒绝，菜单按钮就是假的。
                    // 量程与 InteriorDeviceDataAnchors 的播种/面板实测同口径：
                    // Power 840W / 量程 0~1000 / 正常 0~900；Status 为开/关两态。
                    AddProperty(m, "Power", "Power", TwinPropertyKind.Float, "W", 0f, 1000f);
                    AddAction(m, "SetPower", true, "Power", 0f, 1f, 1f, 500f, 950f, 0f, 0f);
                    AddProperty(m, "Status", "Status", TwinPropertyKind.Float, "", 0f, 1f);
                    break;

                case "PC":
                    // ══════════════════════════════════════════════════════════════
                    // 【D6 · 2026-11-02 核实结论】这里的量程分**两种语义**，必须分开
                    // ══════════════════════════════════════════════════════════════
                    //
                    // 台账 D6 原写：「catalog 主流是 `Max: 300`（单台），这里声明
                    // `0~3000`，两者任一为真另一个就错」。核实结果：**两个都对，
                    // 错的是这里只写了整间那一套，没管单台点位**。
                    //
                    // catalog 实测（`TwinCatalog_Mock.asset`，21 个 PC 点位）：
                    //   · `ClassComputer/PC/Room_01`   Max 3600  —— **整间**聚合点
                    //   · `ClassComputer/PC/Master_01` Max 300   —— 单台
                    //   · `Seat_01..18`                Max 300   —— 单台 ×18
                    //   · `ClassTeachers/PC/Room_01`   Max 300   —— 单台（那间只有 1 台）
                    // 即 20 个是单台 300，只有 1 个是整间 3600。**主流是 300。**
                    //
                    // ── 为什么不能一律写成 300，也不能一律写 3000 ──────────────
                    // 一律 300：`Room_01` 满编 18×180=3240 直接顶穿，永远告警。
                    // 一律 3000：18 个 Seat 的告警线变成 2900 —— 单台电脑永远"健康"，
                    //            量程形同虚设，而 MockSignalGenerator 的基线从阈值派生，
                    //            波形也会跟着跑偏（2026-10-22 那条假告警就是这个病）。
                    //
                    // 所以改成**按点位自己的 catalog 量程**生成：
                    // `For()` 本来就收到了 `twinId` 参数，只是从来没读它。
                    // 这里把量程从"类型常量"换成"这个点位的数据源声明"——
                    // 与 `TwinAnchor.WattScaleOf` 同一个思路：**只信数据源自己说的**。
                    //
                    // ── 为什么回读区间也要跟着变（这是真 bug，不是注释问题）─────
                    // 原来 `ExpectOn` 写死 800~2200（整间 10 台的语义）。
                    // 而 `MockDeviceAgent.ApplyState` 对 **每个 Seat** 都写 180W。
                    // 于是「联动开机」下发的 18 条命令，每一条回读都会比：
                    //     实际 180W  ∈ [800, 2200]?  → false
                    // 全部判 `Mismatch`（"设备状态与期望不一致"），18 条全 Failed。
                    // 命令明明执行了、屏幕也亮了，日志却全是失败 —— 答辩现场最难解释的那种。
                    // 现在 `ExpectOn` 由同一份量程推出：单台 300 → 期望 150~300；
                    // 整间 3600 → 期望 800~3240（放宽到满编附近，容"确实只开了几台"）。
                    {
                        float pcMax = MetricMaxOf(twinId, "Power", 300f);

                        // 整间 vs 单台的判定用**量程**，不用 TwinId 前缀：
                        // 以后再多一间机房、或多一台单机，不用回来加 case。
                        // 阈值 600 取在单台 300 与整间 3600 之间，两侧都有 2 倍余量。
                        bool wholeRoom = pcMax > 600f;

                        AddProperty(m, "Power", "Power", TwinPropertyKind.Float, "W", 0f, pcMax);

                        // 【为什么加 OnCount】房间级点位最容易回答的问题不是「耗多少瓦」，
                        // 而是「开了几台」。10 台 × 180W 的功耗数字看不出「有 2 台没开」。
                        //
                        // 【D6 同批】原来这里写死 `0~30`，对单台机是错的（"开机 1 台 / 上限 30 台"），
                        // 整间机房的 catalog 又声明的是 `0~18`（18 个座位），30 也对不上。
                        // 现在同样从 catalog 读，读不到才退回：
                        //  · 整间 → 用 `pcMax/180` 粗估（3600/180=20，与实际 18 台同量级）
                        //  · 单台 → 1
                        float onCountMax = MetricMaxOf(twinId, "OnCount",
                                              wholeRoom ? Mathf.Max(1f, Mathf.FloorToInt(pcMax / 180f)) : 1f);
                        AddProperty(m, "OnCount", "OnCount", TwinPropertyKind.Int, "台", 0f, onCountMax);

                        // 回读区间按量程推：
                        //  · 单台（300）：开 = 180W → 期望 150~300（留出不同机型差异）
                        //  · 整间（3600）：开 = 台数×180 → 期望 800~3240
                        //    下限 800 保留原来的宽松度（"确实只开了 6 台"不该判失败）
                        float onMin = wholeRoom ? 800f : pcMax * 0.5f;
                        float onMax = wholeRoom ? pcMax * 0.9f : pcMax;

                        AddAction(m, "SetPower", true, "Power", 0f, 1f, 1f, onMin, onMax, 0f, 1f);
                    }
                    break;

                case "Door":
                    AddProperty(m, "Open", "Open", TwinPropertyKind.Bool, "0/1", 0f, 1f);
                    AddAction(m, "SetOpen", true, "Open", 0f, 1f, 1f, 0.99f, 1.01f, -0.01f, 0.01f);
                    break;

                case "Projector":
                    // 【P19】投影仪。量程照真实教室吊装投影机（约 300W 灯泡机）。
                    //
                    // 为什么带 `LampHours`：投影仪和灯、空调不一样，它有一个**只会往上走**的
                    // 计数（灯泡寿命）。这是它最该被孪生体盯住的量 —— 比"开没开"更有价值。
                    // 也让"开机"这件事在卡片上有第二处能看出反应（小时数在涨）。
                    AddProperty(m, "Power", "Power", TwinPropertyKind.Float, "W", 0f, 400f);
                    AddProperty(m, "LampHours", "LampHours", TwinPropertyKind.Int, "h", 0f, 10000f);
                    // 开机 → 约 310W（含风扇与信号板）；关机 → 0W（待机功耗太小，按 0 算）
                    AddAction(m, "SetPower", true, "Power", 0f, 1f, 1f, 150f, 400f, 0f, 5f);
                    m.Events.Add("LampEndOfLife");
                    break;

                case "Bell":
                    // 【P19】上课铃（校园广播打铃终端）。
                    //
                    // ⚠️ 这是本项目第一个**「动作型」设备** —— 它不是"开/关两种稳态"，
                    // 而是"响 N 秒然后自己停"。所以：
                    //   · `Ring` 只是"此刻在不在响"，设备侧 3 秒后自己置 0；
                    //   · 界面上不能做成常开开关，否则用户会以为铃可以一直响。
                    // 表现层（`TwinDevicePresenter.SyncBell`）只认 `Ring`，
                    // 不关心"是谁让它响的"（定时器还是人手点）—— 这条分界和别的设备一致。
                    AddProperty(m, "Ring", "Ring", TwinPropertyKind.Bool, "0/1", 0f, 1f);
                    AddProperty(m, "Volume", "Volume", TwinPropertyKind.Float, "%", 0f, 100f);
                    // 回读判据：响 = Ring ∈ [0.99, 1.01]，停 = Ring ∈ [-0.01, 0.01]
                    AddAction(m, "SetRing", true, "Ring", 0f, 1f, 1f, 0.99f, 1.01f, -0.01f, 0.01f);
                    break;

                default:
                    // Sensor / Alarm：只读。没有动作 = 面板上不会出现按钮（不是灰按钮）
                    if (category == "Sensor")
                    {
                        AddProperty(m, "Temperature", "Temperature", TwinPropertyKind.Float, "°C", 10f, 35f);
                        AddProperty(m, "Humidity", "Humidity", TwinPropertyKind.Float, "%RH", 20f, 80f);
                    }
                    else if (category == "Alarm")
                    {
                        AddProperty(m, "Smoke", "Smoke", TwinPropertyKind.Float, "obs/m", 0f, 100f);
                    }
                    break;
            }

            ForceReadOnly(m);
            return m;
        }

        /// <summary>
        /// 把所有属性强制标成不可写。
        ///
        /// 【为什么要有这一步，而不是只在构造时写 false】
        /// 属性是序列化字段，Inspector 里能改。只要有一个属性的 writable 被打开，
        /// 将来就一定有人写「命令成功后顺手把状态写回去」—— 而那就是假闭环的入口。
        /// 所以在**每次取模型时**强制复位，把这条红线做成结构，而不是靠自觉。
        /// </summary>
        public static void ForceReadOnly(TwinDeviceModel model)
        {
            if (model == null || model.Properties == null) return;
            for (int i = 0; i < model.Properties.Count; i++)
            {
                if (model.Properties[i] != null) model.Properties[i].Writable = false;
            }
        }

        /// <summary>
        /// 取某个点位的设备模型：优先用点位目录里的（可被 Inspector 覆盖），
        /// 目录里没有就按锚点的 Category 现场派生。
        ///
        /// 【为什么统一放这里】命令中心、设备代理、卡片控制区三处都要同一个答案。
        /// 各自实现一遍的话，迟早出现「面板认为可控、设备认为不支持」这种对不上的情况。
        /// </summary>
        public static TwinDeviceModel Resolve(string twinId)
        {
            if (string.IsNullOrEmpty(twinId)) return null;

            TwinRuntime runtime = TwinRuntime.Instance;
            if (runtime == null) return null;

            TwinCatalog catalog = runtime.Catalog;
            TwinPointDefinition point = catalog != null ? catalog.Find(twinId) : null;
            if (point != null) return point.GetDeviceModel();

            TwinAnchor anchor;
            if (runtime.Registry != null && runtime.Registry.TryGet(twinId, out anchor) && anchor != null)
                return For(anchor.Category, anchor.Zone, twinId);

            return null;
        }

        /// <summary>
        /// 启动时盘一次账：32 个点位的模型到底从哪来。
        ///
        /// 【为什么需要这一行日志】
        /// 「资产里的 DeviceModel 填过没有」这个问题，翻 Inspector 是看不出来的：
        /// 反序列化出来的空壳不是 null，Inspector 里显示成一个折叠的、展开全空的条目，
        /// 和「填了一半」长得一模一样。所以只能数内容 —— 而数内容这件事应该在运行时自己说，
        /// 不能靠人去看 YAML。
        ///
        /// 判定口径：
        ///   · 资产内填了 = Actions 或 Properties 非空（Type 单独填了不算，仍会派生）
        ///   · 派生 = 资产里没有内容，按 Category 现场算
        /// 两者之和应当等于点位总数。对不上就说明目录漏了点。
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void LogInventoryOnLoad()
        {
            TwinRuntime runtime = TwinRuntime.Instance;
            TwinCatalog catalog = runtime != null ? runtime.Catalog : null;
            if (catalog == null || catalog.Points == null || catalog.Points.Count == 0)
            {
                // 不是致命错：Resolve 会退到「按锚点 Category 派生」，功能还在。
                // 但阈值会跟着丢（量程/警告线在目录里），所以要说出来。
                Debug.LogWarning("[TwinModel] 点位目录没挂上（TwinRuntime._catalog 为空）——" +
                                 "设备模型只能按锚点 Category 现场派生，卡片上的阈值也会缺");
                return;
            }

            int total = 0, fromAsset = 0, commandable = 0;
            for (int i = 0; i < catalog.Points.Count; i++)
            {
                TwinPointDefinition p = catalog.Points[i];
                if (p == null) continue;
                total++;
                if (p.HasSerializedModel) fromAsset++;

                TwinDeviceModel m = p.GetDeviceModel();
                if (m != null && m.CanCommand) commandable++;
            }

            Debug.Log("[TwinModel] 点位 " + total + " 个：资产内填了模型 " + fromAsset +
                      " 个，运行时派生 " + (total - fromAsset) + " 个；" +
                      "其中有动作（可命令）" + commandable + " 个；" +
                      "控制白名单开放 " + TwinControlScope.Count + " 个");
        }

        /// <summary>
        /// 由「动作 + 参数」推出回读判据。返回 false = 该动作没有判据，不许下发。
        /// </summary>
        public static bool TryBuildExpectation(TwinDeviceModel model, string action, float value,
                                               out string metric, out float min, out float max)
        {
            metric = null;
            min = 0f;
            max = 0f;

            TwinActionDefinition def = model != null ? model.FindAction(action) : null;
            if (def == null || string.IsNullOrEmpty(def.ExpectMetric)) return false;

            metric = def.ExpectMetric;

            if (def.Discrete)
            {
                bool on = value >= 0.5f;
                min = on ? def.ExpectOnMin : def.ExpectOffMin;
                max = on ? def.ExpectOnMax : def.ExpectOffMax;
            }
            else
            {
                min = value - def.ExpectTolerance;
                max = value + def.ExpectTolerance;
            }
            return true;
        }

        /// <summary>
        /// 取该点位在 catalog 里声明的指标量程上限；取不到就退回给定的类型默认值。
        ///
        /// ── 为什么需要它（D6）──────────────────────────────────────────────
        /// `For()` 一直收到 `twinId`，但从来没用过它 —— 所有量程都按 `Category`
        /// 一拍脑袋定死。于是同一个 `PC` 类型下，"整间机房 3600W" 和
        /// "单台电脑 300W" 被迫共用一个数：写 3000 单台永远不告警，写 300 整间永远告警。
        ///
        /// 量程是**这个点位的属性**，就写在 catalog 里，直接读它即可 ——
        /// 和 `TwinAnchor.WattScaleOf` 是同一个思路：**只信数据源自己声明的**。
        ///
        /// ── 为什么要 `runtime == null` 兜底 ────────────────────────────────
        /// 编辑器态（未进 Play）调 `For()` 时 `TwinRuntime.Instance` 还没有，
        /// 这时必须退回类型默认值，不能抛异常也不能返回 0 —— 返回 0 会让
        /// 量程变成 0~0，所有读数都判告警。
        /// </summary>
        private static float MetricMaxOf(string twinId, string metric, float fallback)
        {
            if (string.IsNullOrEmpty(twinId) || string.IsNullOrEmpty(metric)) return fallback;

            TwinRuntime runtime = TwinRuntime.Instance;
            TwinCatalog catalog = runtime != null ? runtime.Catalog : null;
            TwinPointDefinition point = catalog != null ? catalog.Find(twinId) : null;
            TwinMetricDefinition def = point != null ? point.FindMetric(metric) : null;

            // 量程必须为正：catalog 里写 0 或负数是配置错误，退回默认值更安全
            if (def == null || def.Max <= 0f) return fallback;
            return def.Max;
        }

        private static void AddProperty(TwinDeviceModel m, string name, string metric,
                                        TwinPropertyKind kind, string unit, float min, float max)
        {
            TwinPropertyDefinition p = new TwinPropertyDefinition();
            p.Name = name;
            p.Metric = metric;
            p.Kind = kind;
            p.Unit = unit;
            p.Min = min;
            p.Max = max;
            p.Writable = false;
            m.Properties.Add(p);
        }

        private static void AddAction(TwinDeviceModel m, string name, bool discrete, string expectMetric,
                                      float min, float max, float step,
                                      float onMin, float onMax, float offMin, float offMax)
        {
            TwinActionDefinition a = new TwinActionDefinition();
            a.Name = name;
            a.Discrete = discrete;
            a.ExpectMetric = expectMetric;
            a.Min = min;
            a.Max = max;
            a.Step = step;
            a.ExpectOnMin = onMin;
            a.ExpectOnMax = onMax;
            a.ExpectOffMin = offMin;
            a.ExpectOffMax = offMax;
            m.Actions.Add(a);
        }
    }

    /// <summary>
    /// 控制开放范围。
    ///
    /// 【为什么要有白名单】不是所有「有动作」的设备都该立刻开放。
    /// 判据是**表现层能不能跟上**：点了之后场景里必须有反应，否则用户只会得出
    /// 「这个按钮是假的」——那比不开放更糟。
    ///
    /// 所以白名单只放「表现层已接管」的设备类型：
    ///   · Light     —— 灯管发光 + 点光源（P13）
    ///   · AC        —— 收到命令时「滴滴」（P13）
    ///   · Door      —— 绕门轴转动，开/关有动画（P17 / P18 / P19）
    ///   · PC        —— 显示器屏幕整块亮起（P19，靠 `_EmissionMap` 遮罩只点屏幕区）
    ///   · Projector —— 幕布整块亮起（P19）。**只点幕布**：投影仪本体是个吊在黑板上方的
    ///                  深色小盒子，亮了也看不出来；幕布才是「一眼就知道开了」的那个面
    ///   · Bell      —— 播铃声 + 警报器闪烁（P19）
    ///
    /// 还**没**开放的（可命令点位里剩下的这些）：
    ///   · Heat 9 台 —— 没有可视化部件（只有阀门开度数字），点了看不出反应
    ///   · PC 1 台   —— `ClassTeachers/PC/Room_01`：那间房是 `Computer03`，
    ///                  模型只有机箱 + 键鼠，图集里没有屏幕 → 「开机屏幕亮」做不出来。
    ///                  （`ClassComputer` 那间是 `Monitor04`，屏幕是图集里一块纯黑矩形，
    ///                   所以能生成 `_EmissionMap` 遮罩 —— 两台 PC 的结论不同，是因为模型不同。）
    ///
    /// 扩展方式：往 Ids 数组里加点位即可，UI、设备代理、表现层三处都从这一处取。
    /// </summary>
    public static class TwinControlScope
    {
        private static readonly string[] Ids =
        {
            // ---- 照明 10 盏（10 个房间各一盏，一个点位代表**整个房间的照明**）----
            "Class1-2/Light/Main_01",
            "Class1-3/Light/Main_01",
            "Class1-4/Light/Main_01",
            "Class2-1/Light/Main_01",
            "Class2-2/Light/Main_01",
            "ClassComputer/Light/Main_01",
            "ClassDirector/Light/Main_01",
            "ClassTeachers/Light/Main_01",
            "Corridor1/Light/Main_01",
            "Corridor2/Light/Main_01",

            // ---- 空调 5 台 ----
            "Class1-2/AC/Unit_01",
            "Class1-3/AC/Unit_01",
            "Class1-4/AC/Unit_01",
            "Class2-1/AC/Unit_01",
            "ClassDirector/AC/Unit_01",

            // ---- 门 6 扇（P17 一扇 + P18 补五扇）----
            // 锚点都挂在 `Door07a` 实例本身（不是标记牌），所以三维里点得到、面板里也点得到。
            // 场景里一共 12 扇 Door07a，剩下 6 扇在东翼（体育馆那一侧）——
            // 那几间房 P18 时还没有分区，门只能看数字不能转，所以当时**有意不绑**。
            // P19 扩了 `SportRoom1/2/3` 三个分区之后这 6 扇就能绑了，见下面。
            "Class2-1/Door/Entrance_01",
            "ClassComputer/Door/Entrance_01",
            "Class1-2/Door/Entrance_01",
            "Class1-3/Door/Entrance_01",
            "Class1-4/Door/Entrance_01",
            "Class2-2/Door/Entrance_01",

            // ---- 【P19】照明 2 盏（食堂餐厅 / 体育器材室）----
            // 这两间房以前连分区都没有，点不了灯不是"控制坏了"，是根本没建点位。
            "Kitchen/Light/Main_01",
            "SportRoom1/Light/Main_01",

            // ---- 【P24】照明 4 盏（2026-10-26 补）----
            // 扫描确认这 4 间房**有灯具模型、但没有锚点**，所以三维里点上去没反应：
            //   ActZal      12 盏（y≈7.7，两排各 6）
            //   SportHall   12 盏 `LightLum01_03`（y≈7.4，篮球场大灯）
            //   SportRoom2   4 盏 / SportRoom3  4 盏
            // 锚点由 `P24 灯锚点 / ①` 工具挂在「离房间中心最近的那盏灯」上，
            // 表现层再按 `anchor.Zone` + 房间范围 + 楼层（±1.6m）把整间房收进来。
            //
            // ⚠️ 原先这里写着「礼堂故意不建点位，因为它没有吊灯」——
            //    2026-10-26 用户已经给礼堂补了 12 盏吊灯（y≈7.7），那条理由不再成立。
            "ActZal/Light/Main_01",
            "SportHall/Light/Main_01",
            "SportRoom2/Light/Main_01",
            "SportRoom3/Light/Main_01",

            // ---- 【P58 · 2026-11-20 主理人报障】电棒（Tube）点位 9 根黑管修复 ----
            // 78/75/21/79/22/20/109/108/51 这批电棒「通电 42W 却不发光」：
            // 它们的锚点位置（走廊边带 / 房间间隙，如 z=36.5、x=-40.5）在
            // TwinRoomBounds 既有分区矩形之外，CollectLampGroup 的
            // Contains(zone, 灯管位置) 把它们全部剔出代表灯的收集组 →
            // 表现层永不接管 → 黑管。对照组 076/073/074 恰落在矩形内所以正常。
            // 修法：把 9 根直接加进同步白名单 —— SyncOne 会以锚点自己的
            // VisualTarget（它头顶那根灯管）为 main 建表现，emission 跟随
            // Power/亮度，与 076 完全同源。**不含 SportHall 篮球场探照灯**
            //（主理人 2026-11-20 明确排除；Main_01 原有照明行为不变）。
            "Corridor2/Light/Tube_078",
            "Corridor2/Light/Tube_075",
            "Corridor2/Light/Tube_079",
            "ActZal/Light/Tube_021",
            "ActZal/Light/Tube_022",
            "ActZal/Light/Tube_020",
            "SportRoom1/Light/Tube_109",
            "SportRoom1/Light/Tube_108",
            "Class2-2/Light/Tube_051",

            // ---- 【P19】门 4 扇（礼堂双开门 + 体育馆三间）----
            // 礼堂那扇是 `DoorDouble02`（双开），枢轴在 (-43.09, 3.56, 30.69)，
            // 与 `Door07a` 不是同一个预制体，表现层按「两扇门叶各转一半」处理。
            "ActZal/Door/Entrance_01",
            "SportRoom1/Door/Entrance_01",
            "SportRoom2/Door/Entrance_01",
            "SportRoom3/Door/Entrance_01",

            // ---- 【P20】体育馆走廊入口（带玻璃的木门 `Door02Wood1`）----
            // 这扇门以前**完全没接数据**（用户点了卡片写"未选中点位"）。
            // 它和 Door07a 的结构不一样：根节点是容器，真正的门扇在孙子节点 `door02_1` 上，
            // 表现层因此改成"根自己没渲染器时，往下找真正的门扇"（见 CollectDoorLeaves）。
            "SportGate/Door/Entrance_01",

            // ---- 【P20】食堂（餐厅）大门 ----
            // 和体育馆入口同一套结构：`Door02Wood1`（门扇，模型是开着的）+ `Door02_OpenedWood1`（门框）。
            // 之前完全没接数据（用户点上去卡片写"未选中点位"）。
            "Kitchen/Door/Entrance_01",

            // ---- 【P19】投影仪 2 台 ----
            // 计算机教室（1F）与教师办公室（2F）各一台，都带电动幕布。
            // 开机 = 幕布亮 + 镜头亮，关机 = 全灭。
            "ClassComputer/Projector/Main_01",
            "ClassTeachers/Projector/Main_01",

            // ---- 【P19】机房电脑 ----
            // 点位语义是「**整间机房**的电脑」，所以开机 = 19 台显示器同时亮。
            // 教师办公室那台（`ClassTeachers/PC/Room_01`）**不开放**：
            // 那间房用的是 `Computer03`，模型只有机箱 + 键鼠，图集里**没有屏幕**，
            // 开机在三维里不会有任何反应 —— 理由和暖气一样，见上面 P18 的注释。
            "ClassComputer/PC/Room_01",

            // ---- 【P26】机房主脑电脑 ----
            // 原来的 `PC/Room_01` 语义是「**整间机房**的电脑」，19 台一个点位，
            // 没法表达「只开主脑」和「联动开机」的区别。
            // 所以拆成两个：主脑 1 台 + 其余 18 台。
            //
            // ⚠️ 拆点之后 `BuildScreen` 必须把主脑那台从 `Room_01` 里**排除掉**，
            //    否则两个点位抢同一批显示器，点「普通开机」19 台全亮。
            //    见 `TwinDevicePresenter.BuildScreen` 里的 masterT 排除。
            //
            // 锚点由菜单 `P26 主脑 / ① 挂锚点与交互点` 生成（先选中主脑那台显示器再点）。
            "ClassComputer/PC/Master_01",

            // ---- 【P19】上课铃 ----
            // 场景里没有任何"铃"的模型，只有走廊墙上的 3 台 `Alarm01`（消防声光警报器）。
            // 其中一台已经被 `Corridor1/Alarm/Fire_01` 占用，铃挂在**另一台**上
            // （同一个物体上不放两个锚点 —— 一个属性只能有一个主人，99 号清单第 19 条）。
            "Corridor1/Bell/Speaker_01",

            // ---- 【P60】饮水机 2 台（静态白名单，**不走 RegisterDynamic**）----
            //
            // 【为什么要加进这张表】走近饮水机弹「接水 / 电源关 / 加热」三个按钮，
            // 但点电源报「该设备暂未接入控制」—— TwinCommandCenter.TrySend 的
            // `TwinControlScope.IsEnabled(twinId)` 判据查的就是这张表。
            // 锚点由 InteriorDeviceDataAnchors 挂（zone/Water/Dispenser_NN，只写数据），
            // 之前没人把它们登记为受控点位，所以按钮是假的。
            //
            // 【为什么不用 RegisterDynamic】P45 血泪教训：那个方法让 123 根电棒进
            // ControlScope，Presenter 给每盏建 intensity=2.0 点光源 → 全场景过曝，
            // 主理人已裁决回退。饮水机是 2 台、TwinId 固定、场景不变，
            // 静态白名单零风险，也不需要任何运行时注册（那正是过曝链的入口）。
            //
            // 【前置条件已核对】Dispenser 设备模型有 SetPower 动作 + Power 回读判据
            // （本文件 case "Dispenser"，P59 已补），CommandCenter 的
            // TryBuildExpectation 有判据 → 不会报「该动作没有回读判据」。
            "Corridor1/Water/Dispenser_01",
            "Corridor1/Water/Dispenser_02",
        };

        public static bool IsEnabled(string twinId)
        {
            if (string.IsNullOrEmpty(twinId)) return false;

            for (int i = 0; i < Ids.Length; i++)
            {
                if (string.Equals(Ids[i], twinId, StringComparison.Ordinal)) return true;
            }

            // 【P3】机房座位是**批量生成**的（Seat_01..18），逐个列进 Ids 既冗长又容易漏。
            // 用前缀判定，以后增删座位不用改这张表。
            //
            // 注意：这里**只影响"能不能发命令"**，不影响"走近会不会弹交互菜单" ——
            // `TwinInteractPrompt.FindBest` 的候选只收 Door / Light，
            // PC 类型本来就不进那个菜单（主脑的菜单由 TwinPcMenuDriver 单独管）。
            // 所以主理人要求的「面板内可控制、走近不弹按钮」正好成立。
            if (twinId.StartsWith("ClassComputer/PC/Seat_", StringComparison.Ordinal)) return true;

            return false;
        }

        /// <summary>全部受控点位。表现层要逐个遍历它们，所以只读暴露出去。</summary>
        public static IReadOnlyList<string> All { get { return Ids; } }

        public static int Count { get { return Ids.Length; } }
    }
}
