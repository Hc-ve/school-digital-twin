using System;
using System.Collections.Generic;
using UnityEngine;
using SchoolTwin.Command;   // 【P59 编译修复】TwinCommandCenter / CommandAction 都在此命名空间
using SchoolTwin.Twin;
using SchoolTwin.Core;
using SchoolTwin.Player;
using SchoolTwin.Interaction;
using SchoolTwin.Weather;

namespace SchoolTwin.UI
{
    /// <summary>
    /// 【P59 · 2026-11-20 主理人委托】饮水机交互驱动器 —— 靠近出菜单（机房交互同款），
    /// 三项：接水（出水粒子 + 流水声）/ 电源 开关（命令链路 + 指示灯）/ 加热（指示灯 + 咕嘟声 + 蜂鸣）。
    ///
    /// 结构与 <see cref="TwinPcMenuDriver"/> 同构：AfterSceneLoad 自举、挂
    /// <see cref="TwinInteractMenu.Ensure"/> 之下、Update 按「角色-饮水机距离」仲裁显隐，
    /// 菜单 UI/滚轮/E 确认/多驱动器 LateUpdate 仲裁全部复用 TwinInteractMenu（零 UI 新代码）。
    ///
    /// ── 现实交互对照（调研口径）─────────────────────────────────────
    /// 现实饮水机：① 按压龙头出水（按住出、松手停）→「接水」= 出水粒子 3.5s + 流水声；
    /// ② 加热开关与红/绿指示灯（红灯亮=加热中，水开跳绿灯并蜂鸣）→「加热」=
    /// 红灯闪烁 + 咕嘟声 + 完成蜂鸣；③ 电源开关（待机/工作）→「电源」走命令链路。
    /// ─────────────────────────────────────────────────────────────────
    ///
    /// 【零资产红线】全部音效程序合成（P14 手法：System.Random、禁 UnityEngine.Random），
    /// 全部几何/粒子运行时构建（P28 惯例），指示灯材质用 Sprites-Default
    ///（Always Included Shaders 实登成员，F22 打包不剥离）。
    ///
    /// 【P14 红线继承】音源 spatialBlend≤0.5 / maxDistance≥20 / 音量 0.15~0.35 /
    /// 只 Play 不 Pause / OnDisable+OnDestroy 显式释放运行时产物 / 出水口按包围盒几何
    /// 推导（禁按名字找）——本类逐条落地，见各处标注。
    /// </summary>
    public sealed class TwinWaterMenuDriver : MonoBehaviour
    {
        private const float PanelRange = 2.6f;       // 与机房菜单同口径（比交互点 2.2 略大）
        private const float PourSeconds = 3.5f;      // 接水时长（现实一杯水 ~3~4s）
        private const float BoilSeconds = 4f;        // 加热时长（仿真压缩）
        private const float PowerOnWatt = 840f;      // 与 InteriorDeviceDataAnchors.DispenserPowerSeed 同源
        private const float MergeDistance = 0.6f;    // 物理对象去重：两台数据点位挂同一机身（实测 Dispenser_01/02 同位置）

        private static readonly Vector2 Anchor = new Vector2(0.26f, 0.62f);  // 与机房菜单同屏位

        private Transform _player;
        private Camera _cam;
        private float _nextScan;
        private TwinWaterFeedback _feedback;         // 当前靠近的饮水机的反馈组件
        private string _targetId;                    // 当前菜单目标的 TwinId（去重后）
        private float _pourUntil = -1f;
        private float _boilUntil = -1f;

        private readonly List<TwinInteractMenu.Item> _items = new List<TwinInteractMenu.Item>(4);
        private readonly List<TwinAnchor> _sites = new List<TwinAnchor>(8);      // 去重后的物理饮水机
        private readonly List<Transform> _siteBodies = new List<Transform>(8);   // 对应机身（反馈组件宿主）

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindObjectOfType<TwinWaterMenuDriver>(true) != null) return;
            if (TwinRuntime.Instance == null) return;    // 只在孪生场景挂（TwinWeatherBootstrap 同判据）
            GameObject go = new GameObject("[TwinWaterMenuDriver]");
            go.transform.SetParent(TwinInteractMenu.Ensure().transform, false);
            go.AddComponent<TwinWaterMenuDriver>();
            Debug.Log("[P59] 已自动挂载饮水机交互驱动器（TwinWaterMenuDriver）");
        }

        // ---------------------------------------------------------------- 主循环

        private void Update()
        {
            TwinInteractMenu menu = TwinInteractMenu.Ensure();

            if (_player == null) { _player = FindPlayer(); if (_player == null) { menu.Hide(); return; } }
            if (_cam == null) { _cam = Camera.main; if (_cam == null) { menu.Hide(); return; } }

            // 反馈计时推进（灰显文案在 BuildItems 里按这两个时间出）
            if (_feedback != null && _pourUntil > 0f && Time.time >= _pourUntil) _pourUntil = -1f;
            if (_feedback != null && _boilUntil > 0f && Time.time >= _boilUntil) _boilUntil = -1f;

            // 目标扫描低频（0.25s）：361 锚点里只有 2 台饮水机，按 Category 过滤后去重
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + 0.25f;
                ScanSites();
            }

            // 距离仲裁（与 TwinPcMenuDriver 同款：最近一台 ≤ PanelRange 才出菜单）
            Transform best = null;
            string bestId = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < _sites.Count; i++)
            {
                TwinAnchor a = _sites[i];
                if (a == null || !a.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(a.transform.position, _player.position);
                if (d < bestDist) { bestDist = d; best = _siteBodies[i]; bestId = a.TwinId; }
            }
            if (best == null || bestDist > PanelRange) { menu.Hide(); _feedback = null; _targetId = null; return; }

            if (_freeCamActive()) { menu.Hide(); return; }

            _targetId = bestId;
            _feedback = TwinWaterFeedback.Ensure(best, BestZone(bestId));
            menu.Show(BuildItems(), Anchor);
        }

        private bool _freeCamActive()
        {
            // 与 TwinPcMenuDriver 同口径：观景模式下不弹面板（E 键归自由相机）
            if (_freeCam == null) _freeCam = FindObjectOfType<FreeCameraController>(true);
            return _freeCam != null && _freeCam.enabled;
        }

        private FreeCameraController _freeCam;

        private static Transform FindPlayer()
        {
            TwinPlayerController pc = FindObjectOfType<TwinPlayerController>();
            return pc != null ? pc.transform : null;
        }

        // ---------------------------------------------------------------- 目标扫描

        /// <summary>
        /// 扫描饮水机锚点并按**物理对象**去重 —— 实测 Dispenser_01（机身）与
        /// Dispenser_02（机身+水桶）挂在同一位置的两套构件上，是"一台物理设备、
        /// 两个数据点位"。交互菜单按物理对象出（0.6m 内合并，取 TwinId 序号小者），
        /// 否则同一台机器会叠出两份菜单。
        /// </summary>
        private void ScanSites()
        {
            TwinRuntime rt = TwinRuntime.Instance;
            if (rt == null || rt.Registry == null) return;

            _sites.Clear();
            _siteBodies.Clear();
            var all = rt.Registry.All;
            for (int i = 0; i < all.Count; i++)
            {
                TwinAnchor a = all[i];
                if (a == null || !string.Equals(a.Category, "Dispenser", StringComparison.Ordinal)) continue;
                if (!a.gameObject.activeInHierarchy) continue;

                // 物理去重：与已收录的饮水机位置太近 = 同一台
                bool merged = false;
                for (int k = 0; k < _sites.Count; k++)
                {
                    if (Vector3.Distance(a.transform.position, _sites[k].transform.position) <= MergeDistance) { merged = true; break; }
                }
                if (merged) continue;

                _sites.Add(a);
                // 反馈宿主 = VisualTarget（机身构件），没有则锚点自己
                Transform body = a.VisualTarget != null ? a.VisualTarget.transform : a.transform;
                _siteBodies.Add(body);
            }
        }

        private string BestZone(string twinId)
        {
            TwinAnchor a;
            if (TwinRuntime.Instance != null && TwinRuntime.Instance.Registry != null &&
                TwinRuntime.Instance.Registry.TryGet(twinId, out a) && a != null) return a.Zone;
            return "";
        }

        // ---------------------------------------------------------------- 菜单

        private List<TwinInteractMenu.Item> BuildItems()
        {
            bool powerOn = ReadPowerOn();
            bool pouring = _pourUntil > 0f;
            bool boiling = _boilUntil > 0f;

            _items.Clear();
            _items.Add(TwinInteractMenu.Item.LetterItem(
                pouring ? "接水中…" : "接水", "接", TwinInteractMenu.IconKind.None,
                pouring ? null : (Action)OnPour));
                        // 【P60 修复】接水/加热必须以开机为前提：原实现只判"自己是否正在进行"，
            // 关机（Power=0）时两个按钮照样亮、照样能点 —— 主理人实测报障。
            _items[_items.Count - 1] = DisableIfNeeded(_items[_items.Count - 1],
                !powerOn || pouring);

            _items.Add(new TwinInteractMenu.Item(
                powerOn ? "电源 关" : "电源 开",
                powerOn ? TwinInteractMenu.IconKind.PowerOff : TwinInteractMenu.IconKind.Power,
                OnTogglePower));

            _items.Add(TwinInteractMenu.Item.LetterItem(
                boiling ? "加热中…" : "加热", "烧", TwinInteractMenu.IconKind.None,
                boiling ? null : (Action)OnBoil));
            _items[_items.Count - 1] = DisableIfNeeded(_items[_items.Count - 1], !powerOn || boiling);
            return _items;
        }

        private static TwinInteractMenu.Item DisableIfNeeded(TwinInteractMenu.Item it, bool disabled)
        {
            if (!disabled) it.Enabled = true;
            else it.Enabled = false;
            return it;
        }

        private bool ReadPowerOn()
        {
            TwinAnchor a;
            if (TwinRuntime.Instance == null || TwinRuntime.Instance.Registry == null ||
                !TwinRuntime.Instance.Registry.TryGet(_targetId, out a) || a == null) return true;
            TwinValue v;
            return a.TryGetValue("Power", out v) && v.Value > 0.5f;
        }

        // ---------------------------------------------------------------- 动作

        private void OnPour()
        {
            // 关机时禁止接水（灰显之外的竞态防御：菜单可能还没刷新）
            if (!ReadPowerOn()) { TwinToast.Show("请先开启饮水机电源"); return; }
            if (_feedback == null) return;
            _feedback.Pour(PourSeconds);
            _pourUntil = Time.time + PourSeconds;
        }

        private void OnTogglePower()
        {
            if (string.IsNullOrEmpty(_targetId)) return;
            bool powerOn = ReadPowerOn();
            // 【P60 修复】SetPower 命令值是归一化的 0/1（与 PC/灯/投影仪菜单同口径），
            // 不是实际瓦数。原实现发 PowerOnWatt=840 → 840 > action.Max(1) →
            // 「参数超出允许范围」，按钮永远点不动。840 只用于设备侧的功率回读，
            // MockDeviceAgent.ApplyState 收到 1 后自己按 Dispenser 分支换算成 840W。
            float target = powerOn ? 0f : 1f;
            TwinCommandCenter center = TwinCommandCenter.Ensure();
            if (center == null) return;
            string reject;
            if (!center.TrySend(_targetId, CommandAction.SetPower, target, out reject))
            {
                // 【P3-3 同款】被拒绝必须让人看见（TwinPcMenuDriver.Send 同款口径）
                Debug.LogWarning("[P59] 电源开关 → " + _targetId + " 被拒绝：" + reject);
                TwinToast.Show(reject);
                return;
            }
            if (_feedback != null) _feedback.SetPowerIndicator(!powerOn);
            TwinToast.Show(powerOn ? "饮水机已关闭" : "饮水机已开启");
            // 咔哒声（继电器/按键）
            if (_feedback != null) _feedback.Click();
        }

        private void OnBoil()
        {
            // 关机时禁止加热（灰显之外的竞态防御）
            if (!ReadPowerOn()) { TwinToast.Show("请先开启饮水机电源"); return; }
            if (_feedback == null) return;
            _feedback.Boil(BoilSeconds);
            _boilUntil = Time.time + BoilSeconds;
        }
    }

    /// <summary>
    /// 饮水机的表现反馈（每台物理机身一个，懒建）：出水粒子、程序合成音效、加热/保温指示灯。
    ///
    /// 【出水口几何推导（P14-10/22/23 红线：禁按名字找、按几何/比例判据）】
    /// 饮水机贴墙放置是现实惯例 → 机身位置距所属分区矩形**最近的边**就是背面墙 →
    /// 正面朝其反向；出水口位于正面、高度 = 地板 + 0.55×机身高（现实 ~1.0m/机身 1.04m）。
    /// 指示灯在出水口上方 0.12m，左右各一只（红=加热 / 绿=保温）。
    /// </summary>
    internal sealed class TwinWaterFeedback : MonoBehaviour
    {
        private const float SpoutHeightRatio = 0.55f;   // 出水口高度 = 机身高 × 0.55
        private const float SpoutOffset = 0.06f;        // 出水口凸出正面
        private const float PourRate = 90f;             // 出水粒子速率

        private ParticleSystem _pourPs;
        private AudioSource _audio;
        private AudioClip _pourClip, _boilClip, _beepClip, _clickClip;
        private Renderer _heatLamp, _keepLamp;
        private float _boilEnd = -1f;
        private float _blink;
        private bool _powerOn = true;
        private System.Random _rng;

        /// <summary>幂等建件。zone 用于正面推导（所属分区矩形的最近边 = 背墙）。</summary>
        public static TwinWaterFeedback Ensure(Transform body, string zone)
        {
            TwinWaterFeedback f = body.GetComponent<TwinWaterFeedback>();
            if (f == null) f = body.gameObject.AddComponent<TwinWaterFeedback>();
            f.EnsureParts(zone);
            return f;
        }

        private void EnsureParts(string zone)
        {
            if (_pourPs != null) return;   // 幂等（P14-12 同款）

            if (_rng == null) _rng = new System.Random(59011);

            // ── 机身组合包围盒（出水口/指示灯的几何基准）──
            Renderer[] rs = GetComponentsInChildren<Renderer>(true);
            if (rs.Length == 0) return;
            Bounds b = rs[0].bounds;
            for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
            float floorY = b.min.y;
            // 机身高度实测口径 1.04m（WaterCooler_b size.y，InteriorDeviceDataAnchors 挂载实测）；
            // 反馈宿主按去重规则取 _01（纯机身），不会带水桶件抬高包围盒。
            float bodyH = 1.04f;

            // ── 正面推导：所属分区矩形的最近边 = 背墙，正面朝其反向（P14-22 精神：几何推导）──
            Vector2 outward = Vector2.up;  // 默认 +Z
            float minX, maxX, minZ, maxZ;
            if (TwinRoomBounds.TryGetBounds(zone, out minX, out maxX, out minZ, out maxZ))
            {
                // 距四条边的距离（取矩形边，不是墙——饮水机贴的墙就是它靠的那条矩形边）
                float dMinX = Mathf.Abs(b.center.x - minX);
                float dMaxX = Mathf.Abs(maxX - b.center.x);
                float dMinZ = Mathf.Abs(b.center.z - minZ);
                float dMaxZ = Mathf.Abs(maxZ - b.center.z);
                float best = Mathf.Min(Mathf.Min(dMinX, dMaxX), Mathf.Min(dMinZ, dMaxZ));
                if (best == dMinZ) outward = Vector2.up;        // 背墙在 -Z 侧 → 正面朝 +Z
                else if (best == dMaxZ) outward = -Vector2.up;  // 背墙在 +Z 侧 → 正面朝 -Z
                else if (best == dMinX) outward = Vector2.right;
                else outward = Vector2.left;
            }

            // 出水口贴正面：正面法线即 outward（水平）——机身半深按正面朝向取对应轴
            float halfDepth = Mathf.Abs(outward.x) > 0.5f ? b.extents.x : b.extents.z;
            Vector3 spoutPos = new Vector3(b.center.x, floorY + SpoutHeightRatio * bodyH, b.center.z)
                     + new Vector3(outward.x, 0f, outward.y) * (halfDepth + SpoutOffset);

            // ── 出水粒子（水柱）──
            GameObject psGo = new GameObject("WaterPourParticles");
            psGo.transform.SetParent(transform, false);
            psGo.transform.position = spoutPos;
            _pourPs = psGo.AddComponent<ParticleSystem>();
            var main = _pourPs.main;
            main.startLifetime = 0.34f;
            main.startSpeed = 0.5f;
            main.startSize = new ParticleSystem.MinMaxCurve(0.012f, 0.02f);
            main.startColor = new Color(0.72f, 0.85f, 1f, 0.85f);
            main.gravityModifier = 0.8f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 200;
            var em = _pourPs.emission;
            em.enabled = true;
            em.rateOverTime = 0f;                       // 由 Pour(sec) 控制
            var sh = _pourPs.shape;
            sh.enabled = true;
            sh.shapeType = ParticleSystemShapeType.Sphere;
            sh.scale = new Vector3(0.012f, 0.012f, 0.012f);
            var pr = psGo.GetComponent<ParticleSystemRenderer>();
            pr.renderMode = ParticleSystemRenderMode.Billboard;
            pr.maxParticleSize = 0.05f;                 // 近景细水珠（P55 同思路）
            pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            var mat = ProceduralAssets.MakePrecipitationMaterial(
                ProceduralAssets.RainStreak, new Color(0.72f, 0.85f, 1f, 0.85f), "ProcWaterPourMat");
            if (mat != null) pr.sharedMaterial = mat;
            _pourPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            // ── 指示灯 ×2（红=加热 / 绿=保温）—— Sprites-Default 在 Always Included 实登列表（F22 安全）──
            Vector3 lampBase = new Vector3(b.center.x, floorY + SpoutHeightRatio * bodyH + 0.12f, b.center.z)
                             + new Vector3(outward.x, 0f, outward.y) * (halfDepth + 0.02f);
            _heatLamp = CreateLamp("WaterLamp_Heat", lampBase + Vector3.right * 0.0f, new Color(1f, 0.22f, 0.16f));
            _keepLamp = CreateLamp("WaterLamp_Keep", lampBase + Vector3.right * 0.05f, new Color(0.2f, 1f, 0.35f));
            // 初态：保温绿常亮
            SetLamp(_heatLamp, false);
            SetLamp(_keepLamp, true);

            // ── 音源（P14-30：spatialBlend≤0.5 / maxDistance≥20；P14-25：音量 0.15~0.35）──
            _audio = gameObject.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 0.5f;
            _audio.maxDistance = 20f;
            _audio.minDistance = 0.5f;
            _audio.volume = 0.28f;
        }

        private Renderer CreateLamp(string name, Vector3 pos, Color c)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(transform, false);
            go.transform.position = pos;
            go.transform.localScale = new Vector3(0.022f, 0.022f, 0.008f);
            // 无碰撞体：Primitive 自带 BoxCollider，交互拾取不该命中指示灯
            var col = go.GetComponent<Collider>();
            if (col != null) Destroy(col);
            var r = go.GetComponent<Renderer>();
            var m = new Material(Shader.Find("Sprites/Default"));   // Always Included 实登成员（F22）
            m.color = c;
            r.sharedMaterial = m;
            return r;
        }

        private static void SetLamp(Renderer r, bool on)
        {
            if (r == null) return;
            r.enabled = on;
        }

        // ---------------------------------------------------------------- 动作

        /// <summary>接水：出水粒子播 sec 秒 + 流水声。</summary>
        public void Pour(float seconds)
        {
            EnsureParts(null);
            if (_pourPs == null) return;
            var em = _pourPs.emission;
            em.rateOverTime = PourRate;
            _pourPs.Play();
            // 粒子要"播 sec 秒后停"——用延迟关发（StopEmitting 让残留自然落完，P14-05 精神：不 Clear 硬清）
            StartCoroutine(StopPourAfter(seconds));
            PlayClip(ref _pourClip, BuildPourClip(seconds));
        }

        private System.Collections.IEnumerator StopPourAfter(float seconds)
        {
            yield return new WaitForSeconds(seconds);
            if (_pourPs != null)
            {
                var em = _pourPs.emission;
                em.rateOverTime = 0f;
            }
        }

        /// <summary>加热：红灯闪烁 + 咕嘟声，结束蜂鸣、回绿灯。</summary>
        public void Boil(float seconds)
        {
            _boilEnd = Time.time + seconds;
            SetLamp(_keepLamp, false);
            PlayClip(ref _boilClip, BuildBoilClip(seconds));
        }

        /// <summary>电源状态 → 指示灯（开=绿；关=全灭）。</summary>
        public void SetPowerIndicator(bool on)
        {
            _powerOn = on;
            if (!on) { SetLamp(_heatLamp, false); SetLamp(_keepLamp, false); }
            else SetLamp(_keepLamp, true);
        }

        /// <summary>开关咔哒声。</summary>
        public void Click() { PlayClip(ref _clickClip, BuildClickClip()); }

        private void Update()
        {
            // 加热中：红灯闪烁；到时回绿灯 + 蜂鸣
            if (_boilEnd > 0f)
            {
                _blink += Time.deltaTime * 6f;
                SetLamp(_heatLamp, Mathf.Sin(_blink * Mathf.PI) > 0f);
                if (Time.time >= _boilEnd)
                {
                    _boilEnd = -1f;
                    SetLamp(_heatLamp, false);
                    SetLamp(_keepLamp, _powerOn);
                    PlayClip(ref _beepClip, BuildBeepClip());
                }
            }
        }

        // ---------------------------------------------------------------- 音效合成（P14 手法：System.Random，禁全局随机）

        private void PlayClip(ref AudioClip slot, AudioClip clip)
        {
            if (clip == null || _audio == null) return;
            if (slot != null && slot != clip) Destroy(slot);
            slot = clip;
            _audio.clip = slot;
            _audio.Play();     // 整段播完自然结束；不 Pause、不循环（P14-07/32）
        }

        /// <summary>流水声：白噪 → 简易带通（低通差分）→ 幅度慢抖动。全 System.Random（P14-29）。</summary>
        private AudioClip BuildPourClip(float seconds)
        {
            int sr = 22050;
            int n = Mathf.CeilToInt(sr * seconds);
            float[] d = new float[n];
            float lp = 0f, prev = 0f;
            for (int i = 0; i < n; i++)
            {
                float white = (float)(_rng.NextDouble() * 2.0 - 1.0);
                lp += 0.22f * (white - lp);                     // 低通
                float band = lp - prev; prev = lp;              // 高通差分 → 带通（水声主体 1~3kHz 观感）
                float sway = 0.72f + 0.28f * Mathf.Sin(i * 0.0009f * 6.2831f + (float)(_rng.NextDouble() * 0.4));
                d[i] = Mathf.Clamp(band * 2.6f * sway, -1f, 1f) * 0.9f;
            }
            var c = AudioClip.Create("P59WaterPour", n, 1, sr, false);
            c.SetData(d, 0);
            return c;
        }

        /// <summary>咕嘟声：约 0.4s 间隔的低频正弦衰减脉冲串（气泡滚沸）。</summary>
        private AudioClip BuildBoilClip(float seconds)
        {
            int sr = 22050;
            int n = Mathf.CeilToInt(sr * seconds);
            float[] d = new float[n];
            float phase = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / sr;
                float pulseT = t % 0.42f;
                float env = Mathf.Exp(-pulseT * 9f);            // 每个气泡快速衰减
                float f = 170f + 60f * Mathf.Sin(t * 2.1f);     // 气泡音高缓慢漂移
                phase += 6.2831f * f / sr;
                float bubble = Mathf.Sin(phase) * env * 0.55f;
                float hiss = (float)(_rng.NextDouble() * 2.0 - 1.0) * 0.05f * env;
                d[i] = Mathf.Clamp(bubble + hiss, -1f, 1f);
            }
            var c = AudioClip.Create("P59WaterBoil", n, 1, sr, false);
            c.SetData(d, 0);
            return c;
        }

        /// <summary>完成蜂鸣：880Hz 短音双响（与既有提示音同族的"完成"语义）。</summary>
        private AudioClip BuildBeepClip()
        {
            int sr = 22050;
            float sec = 0.34f;
            int n = Mathf.CeilToInt(sr * sec);
            float[] d = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / sr;
                float env = Mathf.Exp(-t * 7f);
                if (t > 0.17f) env = Mathf.Exp(-(t - 0.17f) * 7f) * 0.8f;
                d[i] = Mathf.Sin(6.2831f * 880f * t) * env * 0.5f;
            }
            var c = AudioClip.Create("P59WaterBeep", n, 1, sr, false);
            c.SetData(d, 0);
            return c;
        }

        /// <summary>开关咔哒：6ms 机械噪声脉冲。</summary>
        private AudioClip BuildClickClip()
        {
            int sr = 22050;
            int n = Mathf.CeilToInt(sr * 0.055f);
            float[] d = new float[n];
            float lp = 0f;
            for (int i = 0; i < n; i++)
            {
                float env = Mathf.Exp(-(float)i / sr * 90f);
                float white = (float)(_rng.NextDouble() * 2.0 - 1.0);
                lp += 0.5f * (white - lp);
                d[i] = Mathf.Clamp(lp * 3f, -1f, 1f) * env * 0.7f;
            }
            var c = AudioClip.Create("P59WaterClick", n, 1, sr, false);
            c.SetData(d, 0);
            return c;
        }

        // ---------------------------------------------------------------- 清理（P14-09：显式释放运行时产物）

        private void OnDisable()
        {
            if (_pourPs != null) { var em = _pourPs.emission; em.rateOverTime = 0f; _pourPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); }
        }

        private void OnDestroy()
        {
            if (_pourPs != null) Destroy(_pourPs.gameObject);
            if (_heatLamp != null) Destroy(_heatLamp.gameObject);
            if (_keepLamp != null) Destroy(_keepLamp.gameObject);
            if (_pourClip != null) Destroy(_pourClip);
            if (_boilClip != null) Destroy(_boilClip);
            if (_beepClip != null) Destroy(_beepClip);
            if (_clickClip != null) Destroy(_clickClip);
            if (_audio != null) Destroy(_audio);
        }
    }
}
