using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using SchoolTwin.Data;
using SchoolTwin.Core;
using SchoolTwin.Command;

namespace SchoolTwin.Twin
{
    /// <summary>
    /// 【P48 → P61】全灯源默认日程：所有照明类设备 19:00–06:00 默认开灯，其余时段默认关灯
    /// （主理人 2026-11-19 委托，把 P44 只给路灯做的昼夜联动推广到全部灯源）。
    ///
    /// 【P61 2026-12-01 裁决】OnToHour 07:00 → 06:00：原窗口与视觉 Day 起点错位——
    /// TwinWeatherBridge.ToTimeOfDay 在 06:00 切 Day（环境光回升），而本类 07:00 才关灯，
    /// 06:00–07:00 形成"白天 + 全灯"叠加过曝，且 override 一次写永久生效导致调回时段不恢复。
    /// 与负责人裁决一致：只改时间窗口，不改视觉边界、不改灯光强度。
    ///
    /// ══════════════════════════════════════════════════════════════════
    /// 【范围与口径】
    ///
    ///   · 范围：场景里所有 Category=Light 的锚点（房间主照明 Main_01、
    ///     电棒 Tube、路灯 RoadLamp、体育馆灯），**跳过 Zone=Exterior**——
    ///     路灯的昼夜联动已由 ExteriorLampAnchors 负责，双写无意义。
    ///   · ON：Power=42W / Brightness=80（与既有播种同口径，P46 先例）；
    ///     OFF：Power=0 / Brightness=0。
    ///   · 窗口与路灯同一张表：19:00–06:00（主理人口径），读
    ///     TwinClimate.HourOfDay，时刻来源（真实时钟/表盘）天然统一。
    ///   · 走 MockDataSource.SetOverride —— 与设备播种/用户点按钮同一数据出口，
    ///     表现层 SyncLamp 自动跟随（室内灯 Power>0.5 → 灯管发光）。
    ///
    /// ══════════════════════════════════════════════════════════════════
    /// 【为什么不逐帧重写——"默认"与"用户操作"的边界】
    ///
    /// 只在**窗口翻转的那一拍**批量写入（开→关 / 关→开），两次翻转之间
    /// 一行都不写。这样用户在两次翻转之间手动开关任何一盏灯，都稳定生效；
    /// 下一次翻转（早 7 点/晚 7 点）恢复"默认"，语义正是主理人要的
    /// "默认开启时间 19:00–06:00，其他时间默认关闭"。
    /// 逐帧重写会跟用户命令打架——P26 已为此踩过一次（"状态被波形改掉"）。
    ///
    /// 【首拍为什么要延迟 2.5 秒】MockDeviceAgent.Start（首帧）会给所有
    /// 受控灯播种"开灯态"（Power=42/Brightness=80）。本类 Init 在
    /// AfterSceneLoad 跑得比它早，若立即按窗口写"关"，会被播种覆盖回去。
    /// 延迟 2.5s 再对账一次，播种/日程两个写入源就收敛到同一状态。
    /// </summary>
    public static class LightScheduleEnforcer
    {
        private const float FirstApplyDelay = 2.5f;
        private const float PollSeconds = 0.5f;

        // 【P61】翻转后短窗复核：1s / 2s 各查一次。
        // 为什么需要：MockDataSource.SetOverride 写 ConcurrentDictionary 一次写永久生效，
        // 关灯翻转那一拍若被播种/别的写入源写回 42，_lastOn 已是 false 就不再写第二次
        // → 状态锁死在开态，调回任何时段都不恢复（只有重进 Play 的 ResetStatics 才清）。
        // 为什么只查两次不长期轮询：P26/P48 曾因"每 0.5s 全量重写"踩掉用户手动开关返工。
        // 2 秒后协程结束，回到"两次翻转之间一行不写"的原语义。
        private const float RecheckAt1 = 1.0f;
        private const float RecheckAt2 = 2.0f;
        private const float OnFromHour = 19.0f;
        // 【P61 裁决】7.0 → 6.0：视觉 Day 从 06:00 起（TwinWeatherBridge.ToTimeOfDay :130），
        // 原 07:00 关灯会让 06:00–07:00 出现"白天环境光 + 室内灯全开"叠加过曝，
        // 且状态锁死无法自行恢复。窗口与视觉 Day 起点对齐后根因消除。
        private const float OnToHour = 6.0f;
        private const float PowerOnWatt = 42f;
        private const float BrightnessOn = 80f;

        private static bool _done;
        private static ScheduleRunner _runner;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() { _done = false; _runner = null; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (_done) return;
            if (TwinRuntime.Instance == null) return;   // 只在孪生场景挂
            _done = true;

            GameObject go = new GameObject("[LightSchedule]");
            _runner = go.AddComponent<ScheduleRunner>();
        }

        private sealed class ScheduleRunner : MonoBehaviour
        {
            private float _nextPoll;
            private bool _applied;
            private bool _lastOn;
            private Coroutine _recheck;              // 翻转后短窗复核（同时只有一条）
            private double _flippedAtUtc;            // 翻转时刻，用来识别"之后的用户手动命令"

            private void Update()
            {
                if (!_applied)
                {
                    // 首拍延迟：等 MockDeviceAgent.Start 的播种先落盘，再对账日程
                    if (Time.time < FirstApplyDelay) return;
                    _applied = true;
                    _lastOn = InWindow();
                    ApplyAll(_lastOn);               // 【P61】首拍按窗口实际状态写（原来无条件 true 是 bug）
                    StartRecheck(_lastOn);           // 首拍也要复核：播种正是这一拍之后的覆盖源
                    _nextPoll = Time.time + PollSeconds;
                    return;
                }

                if (Time.time < _nextPoll) return;
                _nextPoll = Time.time + PollSeconds;

                // 【只在窗口状态变化时写】——两次翻转之间一行都不写，
                // 用户手动开关的 override 不被踩（"默认 vs 用户操作"边界）。
                bool on = InWindow();
                if (on != _lastOn)
                {
                    _lastOn = on;
                    ApplyAll(on);
                    StartRecheck(on);                // 【P61】翻转后短窗复核，防覆盖锁死
                }
            }

            /// <summary>开灯窗口判定：19:00–06:00（主理人口径）∧ Exterior 回路之外。</summary>
            private static bool InWindow()
            {
                double h = TwinClimate.HourOfDay % 24.0;
                if (h < 0.0) h += 24.0;
                return h >= OnFromHour || h < OnToHour;
            }

            /// <summary>
            /// 把当前窗口状态写到所有照明类锚点（仅窗口翻转时调用）。
            /// </summary>
            private void ApplyAll(bool on)
            {
                float power = on ? PowerOnWatt : 0f;
                float brightness = on ? BrightnessOn : 0f;

                TwinAnchor[] anchors = Object.FindObjectsOfType<TwinAnchor>(true);
                int written = 0;
                for (int i = 0; i < anchors.Length; i++)
                {
                    TwinAnchor a = anchors[i];
                    if (a == null || a.Category != "Light") continue;
                    if (a.Zone == "Exterior") continue;   // 路灯联动归 ExteriorLampAnchors
                    MockDataSource.SetOverride(a.TwinId, "Power", power);
                    MockDataSource.SetOverride(a.TwinId, "Brightness", brightness);
                    written++;
                }

                Debug.Log("[P48] 灯源日程窗口翻转：" +
                          (on ? "开灯（19:00–06:00 窗口内）" : "关灯（日间默认关）") +
                          "，已写 " + written + " 个照明点位（Power=" + power + "W，Brightness=" + brightness + "）");
            }

            // ══════════════════════════════════════════════════════════════
            // 【P61】翻转后短窗复核
            //
            // 机制：翻转/首拍写完后启动协程，1s、2s 各复核一次；逐灯读实际
            // Power/Brightness，与目标不符才重写该灯（不做全量盲写）。
            //
            // 为什么不会踩掉用户手动开关（P26/P48 血泪教训）：
            //   ① 只在翻转后 2 秒内活动，之后协程结束 —— 不是常驻轮询；
            //   ② 复核前查该灯最近一条命令 Current()，若 SentAtUtc 晚于翻转时刻，
            //      说明翻转后用户手动点过这盏灯 → 跳过（用户的意图优先于"默认"）；
            //   ③ 只重写"与目标不符"的灯 —— 用户已手动设成目标值的灯本来就不动。
            // ══════════════════════════════════════════════════════════════
            private void StartRecheck(bool on)
            {
                if (_recheck != null) StopCoroutine(_recheck);   // 连续翻转：旧的让位给新的
                _flippedAtUtc = TwinClock.NowUtcSeconds();
                _recheck = StartCoroutine(RecheckRoutine(on));
            }

            private IEnumerator RecheckRoutine(bool on)
            {
                yield return new WaitForSeconds(RecheckAt1);
                Reconcile(on);
                yield return new WaitForSeconds(RecheckAt2 - RecheckAt1);
                Reconcile(on);
                _recheck = null;
            }

            private void Reconcile(bool on)
            {
                float targetPower = on ? PowerOnWatt : 0f;
                float targetBrightness = on ? BrightnessOn : 0f;

                TwinCommandCenter center = TwinCommandCenter.Instance;
                TwinAnchor[] anchors = Object.FindObjectsOfType<TwinAnchor>(true);
                int fixedCount = 0;
                for (int i = 0; i < anchors.Length; i++)
                {
                    TwinAnchor a = anchors[i];
                    if (a == null || a.Category != "Light") continue;
                    if (a.Zone == "Exterior") continue;

                    // 翻转后用户手动点过 → 尊重用户，跳过（Current() 在飞优先/否则最近一条）
                    if (center != null)
                    {
                        TwinCommand last = center.Current(a.TwinId);
                        if (last != null && last.SentAtUtc > _flippedAtUtc) continue;
                    }

                    TwinValue pv, bv;
                    bool hasP = a.TryGetValue("Power", out pv);
                    bool hasB = a.TryGetValue("Brightness", out bv);
                    bool match = hasP && hasB &&
                                 Mathf.Abs(pv.Value - targetPower) < 0.5f &&
                                 Mathf.Abs(bv.Value - targetBrightness) < 0.5f;
                    if (match) continue;             // 已经对了就不写（不扰动用户设成同值的灯）

                    MockDataSource.SetOverride(a.TwinId, "Power", targetPower);
                    MockDataSource.SetOverride(a.TwinId, "Brightness", targetBrightness);
                    fixedCount++;
                }
                if (fixedCount > 0)
                    Debug.Log("[P61] 翻转后复核修正 " + fixedCount + " 个灯（目标 Power=" +
                              targetPower + "W / Brightness=" + targetBrightness + "）");
            }
        }
    }
}
