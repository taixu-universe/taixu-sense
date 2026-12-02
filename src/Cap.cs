using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace 感官;

/// <summary>
/// v43 P1：Cap 能力目录段 `Taixu.Sense.Cap.&lt;路&gt;`（**3,200 B = 128 B 头 + 32×96 B 条目**）。
/// 依据 `v43-契约层与动作闭环.md §1`、`v43收敛设计-20261129.md §3.1`、`口径统一 §0 R-02/§2`。
/// 纪律：
///   · **sensor 唯一写者**；1 Hz 心跳或健康变化时整段重写（≤3.2 KB/s MMF 写；**0 GPU 回读**）；
///   · seqlock：发布号 +32 奇=写中/偶=可读；头校验 FNV-1a32 覆盖 [0..28)，写QPC/校验先置 0；
///   · **只写物理能力元数据，不写语义**（段名/版本/kind/健康/原因/提供者/更新率/长度/布局哈希/预算类/
///     隐私占位/槽间隔/时间戳偏移/since QPC/会话ID）；缺失=未登记/off，**不伪造 ok**；
///   · **Cap 不是唯一发现入口**：固定段名约定始终有效；Cap 缺失/损坏 → 读者按约定名打开，不致命；
///   · 布局哈希=**构建期常量**（FNV-1a32 覆盖各自段头布局描述串），Cap 只读、不自引用；
///   · 会话ID 启动生成（QPC 低 16 位，0→1），登记头 +40；语义 ID=会话ID&lt;&lt;16|序号（v43 后续段接入）。
/// 头 128 B：+0 'CAP2'=0x32504143 / +4 u16 版本1 / +6 u16 头长128 / +8 i32 条目数≤32 / +12 i32 条目长96 /
///   +16 i64 写QPC（槽对齐 ±1 槽） / +24 i32 槽率50 / +28 i32 头校验 / +32 i64 发布号 / +40 i32 会话ID / +44..127 保留。
/// 条目 96 B：+0 段名 char[32]（UTF-8，与 --路 实际名一致）/ +32 u16 版本 / +34 u8 kind（1槽环 2快照 3流
///   4控制 5动作 6反馈 7目录 8时间序列）/ +35 u8 健康（0 ok 1 degraded 2 invalid 3 off）/ +36 u16 原因码 /
///   +38 u16 提供者模块ID / +40 f32 更新率Hz（0=事件驱动）/ +44 u32 长度B / +48 u32 布局哈希（构建期常量）/
///   +52 u8 预算类（0回读 1MMF写 2CPU 3无）/ +53 u8 隐私等级占位（v44）/ +54 u16 槽间隔ms（0=非周期）/
///   +56 i64 since QPC / +64 u16 时间戳字段偏移（该段头内时间戳字段；0=无）/ +66 u16 保留 / +68..95 保留。
/// </summary>
public static class Cap道
{
    public static string 名 = "Taixu.Sense.Cap.0";
    public const uint 魔数 = 0x32504143;        // 'CAP2'
    public const int 版本 = 1;
    public const int 头长 = 128, 条目长 = 96, 条目上限 = 32;
    public static readonly int 块长 = 头长 + 条目上限 * 条目长;   // 3,200

    // 健康四态
    public const byte 健康_ok = 0, 健康_degraded = 1, 健康_invalid = 2, 健康_off = 3;
    // kind
    public const byte kind_槽环 = 1, kind_快照 = 2, kind_流 = 3, kind_控制 = 4, kind_目录 = 7, kind_时间序列 = 8;
    // 预算类
    public const byte 预算_回读 = 0, 预算_MMF写 = 1, 预算_CPU = 2, 预算_无 = 3;
    // 原因码（如实；不伪造 ok）
    public const ushort 因_无 = 0, 因_未建 = 1, 因_建失败 = 2, 因_版本不符 = 3, 因_被禁用 = 4,
                          因_视觉管线掉 = 5, 因_听觉管线掉 = 6, 因_上游未写 = 7;

    sealed class 条目
    {
        public string 段名 = "";
        public ushort 版本;
        public byte kind, 健康 = 健康_ok, 预算类 = 预算_MMF写, 隐私 = 0;
        public ushort 原因 = 因_无, 提供者, 槽间隔 = 0, 时间戳偏移 = 0;
        public float 更新率Hz;
        public uint 长度B, 布局哈希;
        public long sinceQPC;
    }

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static long _发布号, _上次写QPC;
    static long _下次写;
    static readonly 条目[] 目录 = new 条目[条目上限];
    static int 目录数;
    static long 会话ID;   // 16 位有效，登记头 +40
    /// <summary>v43 P5：会话ID 公开只读（Track2 轨迹ID 前缀 = 会话ID<&lt;16|序号）。</summary>
    public static long 会话ID公开 => 会话ID;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;
    static byte[] _上次健康 = Array.Empty<byte>();

    static Cap道()
    {
        if (块长 != 3200) throw new InvalidOperationException($"Cap 块长必须 3,200 B，实际 {块长}");
    }

    /// <summary>建段（写者；CreateOrOpen 只允许写者开自己负责的段）。旧段不兼容→打印原因停用 Cap，采集继续。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new byte[头长];
            _va.ReadArray(0, h, 0, 头长);
            uint m = BitConverter.ToUInt32(h, 0);
            int 条目长读 = BitConverter.ToInt32(h, 12);
            if (m != 0 && (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || 条目长读 != 条目长))
            {
                _坏因 = $"旧段不兼容（魔数 0x{m:X8}/版本 {BitConverter.ToUInt16(h, 4)}/条目长 {条目长读}）→ 停用 Cap，采集继续";
                Console.WriteLine("  [Cap] " + _坏因);
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            _发布号 = BitConverter.ToInt64(h, 32);
            if ((_发布号 & 1) != 0) _发布号++;   // 旧段奇发布号（写者死）复位
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            Console.WriteLine("  [Cap] 不可用（" + _坏因 + "）→ 采集继续（Cap 非必需发现入口）");
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
            return;
        }
        会话ID = (long)(钟.微秒() & 0xFFFFL);
        if (会话ID == 0) 会话ID = 1;
        构建目录();
        评估健康();   // 启动即如实评估（Ctl2 缺失=off/上游未写；不伪造 ok）
        写一拍(钟.微秒(), force: true);
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    // ---------- 目录构建（启动时一次；可用性在写时刷新） ----------
    static void 构建目录()
    {
        目录数 = 0;
        // 段名 / v / kind / 提供者 / Hz / 长度 / 布局哈希 / 预算类 / 槽间隔ms / 时间戳偏移 / 依赖
        long 今 = 钟.微秒();
        加(共享.名, 共享.版本, kind_槽环, 1, 50f, (uint)共享.块长(), 0x59BCEBB5, 预算_MMF写, 20, 0, 今, 依赖.无);
        加(共享.Schema名, 1, kind_快照, 1, 0f, (uint)共享.Schema长, 0x7E394FAB, 预算_MMF写, 0, 0, 今, 依赖.无);
        if (图道.启用) 加(图道.名, 图道.版本, kind_快照, 3, 10f, (uint)图道.块长, 0xC7058DEC, 预算_回读, 100, 64, 今, 依赖.视觉);   // v44 M1 B2：--patch2=关 时如实不登记
        加(图道3.名, 图道3.版本, kind_快照, 4, 10f, (uint)图道3.块长, 0x4A541051, 预算_回读, 100, 48, 今, 依赖.视觉);
        加(Fov道.名, Fov道.版本, kind_控制, 5, 50f, (uint)Fov道.块长, 0xF3FC012A, 预算_MMF写, 20, 40, 今, 依赖.无);
        加(Ctl2.名, Ctl2.版本, kind_控制, 6, 50f, 128u, 0xD9F31A3E, 预算_MMF写, 20, 0, 今, 依赖.上层);
        加(变化道.名, 变化道.版本, kind_时间序列, 7, 50f, (uint)变化道.块长, 0x6415E65C, 预算_MMF写, 20, 48, 今, 依赖.视觉);
        加(Win2道.名, Win2道.版本, kind_快照, 8, 2f, (uint)Win2道.块长, 0x1C5CBFE4, 预算_MMF写, 0, 40, 今, 依赖.无);
        加(流场道.名, 流场道.版本, kind_流, 9, 50f, (uint)流场道.块长, 0xEE11E90D, 预算_MMF写, 20, 40, 今, 依赖.视觉);
        加(声源图道.名, 声源图道.版本, kind_流, 10, 10f, (uint)声源图道.块长, 0xDDF0FF07, 预算_MMF写, 100, 40, 今, 依赖.听觉);
        加(Evt2道.名, Evt2道.版本, kind_时间序列, 11, 10f, (uint)Evt2道.块长, Evt2道.布局哈希, 预算_MMF写, 100, 40, 今, 依赖.视觉);   // v43 P2
        加(Space2道.名, Space2道.版本, kind_流, 12, 50f, (uint)Space2道.块长, Space2道.布局哈希, 预算_MMF写, 20, 16, 今, 依赖.听觉);   // v43 P4
        加(Track2道.名, Track2道.版本, kind_流, 13, 50f, (uint)Track2道.块长, Track2道.布局哈希, 预算_MMF写, 20, 16, 今, 依赖.听觉);   // v43 P5
        加(Spec2道.名, Spec2道.版本, kind_时间序列, 14, 100f, (uint)Spec2道.块长, Spec2道.布局哈希, 预算_MMF写, 10, 56, 今, 依赖.听觉);   // v43.10：此前 Cap 缺 Spec2 登记
        加(名, 版本, kind_目录, 99, 1f, (uint)块长, 0x64A30D48, 预算_MMF写, 1000, 16, 今, 依赖.无);
    }

    enum 依赖 { 无, 视觉, 听觉, 上层 }

    static void 加(string 段名, int 版本_, byte kind, ushort 提供者, float 更新率, uint 长度, uint 布局哈希,
                  byte 预算类, ushort 槽间隔, ushort 时间戳偏移, long since, 依赖 依)
    {
        if (目录数 >= 条目上限) return;
        var e = new 条目
        {
            段名 = 段名, 版本 = (ushort)版本_, kind = kind, 提供者 = 提供者, 更新率Hz = 更新率,
            长度B = 长度, 布局哈希 = 布局哈希, 预算类 = 预算类, 槽间隔 = 槽间隔, 时间戳偏移 = 时间戳偏移,
            sinceQPC = since,
        };
        目录[目录数++] = e;
        _依赖[目录数 - 1] = 依;
    }
    static readonly 依赖[] _依赖 = new 依赖[条目上限];

    // ---------- 健康评估（如实；不伪造 ok） ----------
    static bool 眼坏, 耳坏;
    static void 评估健康()
    {
        for (int i = 0; i < 目录数; i++)
        {
            var e = 目录[i];
            byte 值 = 健康_ok; ushort 因 = 因_无;
            switch (e.段名)
            {
                case var _ when e.段名 == 图道.名:
                    if (!图道.可写) { 值 = e.段名.EndsWith(".Patch2.0") ? 健康_off : 健康_invalid; 因 = 因_建失败; }
                    else if (眼坏) { 值 = 健康_invalid; 因 = 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == 图道3.名:
                    if (!图道3.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (眼坏) { 值 = 健康_invalid; 因 = 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == Fov道.名:
                    if (!Fov道.可读) { 值 = 健康_invalid; 因 = 因_建失败; }
                    break;
                case var _ when e.段名 == Ctl2.名:
                    if (!Ctl2.可用) { 值 = 健康_off; 因 = 因_上游未写; }
                    break;
                case var _ when e.段名 == 变化道.名:
                    if (!变化道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (眼坏) { 值 = 健康_invalid; 因 = 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == Win2道.名:
                    if (!Win2道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    break;
                case var _ when e.段名 == 流场道.名:
                    if (!流场道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (眼坏) { 值 = 健康_invalid; 因 = 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == Evt2道.名:
                    if (!Evt2道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (眼坏) { 值 = 健康_invalid; 因 = 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == Space2道.名:
                    if (!Space2道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (耳坏) { 值 = 健康_invalid; 因 = 因_听觉管线掉; }
                    break;
                case var _ when e.段名 == Track2道.名:
                    if (!Track2道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (耳坏 || 眼坏) { 值 = 健康_degraded; 因 = 耳坏 ? 因_听觉管线掉 : 因_视觉管线掉; }
                    break;
                case var _ when e.段名 == Spec2道.名:
                    if (!Spec2道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (耳坏) { 值 = 健康_invalid; 因 = 因_听觉管线掉; }
                    break;
                case var _ when e.段名 == 声源图道.名:
                    if (!声源图道.可写) { 值 = 健康_invalid; 因 = 因_建失败; }
                    else if (耳坏) { 值 = 健康_invalid; 因 = 因_听觉管线掉; }
                    break;
                default:
                    if (!可写 && e.kind != kind_目录) { 值 = 健康_invalid; 因 = 因_建失败; }
                    break;
            }
            if (e.健康 != 值 || e.原因 != 因) { e.健康 = 值; e.原因 = 因; e.sinceQPC = 钟.微秒(); _健康变 = true; }
        }
    }
    static bool _健康变;

    /// <summary>每槽调用：1 Hz 心跳重写；健康四态变化时立即重写（≤4 KB/s）。</summary>
    public static void 每槽跑(long 现, bool 眼坏_, bool 耳坏_)
    {
        if (_va == null) return;
        眼坏 = 眼坏_; 耳坏 = 耳坏_;
        评估健康();
        bool 到点 = 现 >= _下次写;
        if (!到点 && !_健康变) return;
        写一拍(现, force: false);
        _下次写 = 现 + 1_000_000;   // 1 Hz 心跳（Cap 本身即心跳）
    }

    static uint 头FNV(byte[] b)
    {
        uint f = 2166136261;
        for (int i = 0; i < 28; i++)
        {
            byte v = b[i];
            if (i >= 16 && i < 24) v = 0;   // 写QPC（+16..23）；头校验在 +28..31，不在覆盖范围 [0..28)
            f ^= v; f *= 16777619;
        }
        return f;
    }

    /// <summary>整段重写（seqlock）：发布号 奇→写头(128)+条目(32×96)→偶。</summary>
    public static void 写一拍(long 写QPC, bool force)
    {
        if (_va == null) return;
        // 写QPC 用槽时刻（槽对齐 ±1 槽，读者可对槽 T 校验）
        var h = new byte[头长];
        BitConverter.GetBytes(魔数).CopyTo(h, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(h, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(h, 6);
        BitConverter.GetBytes(目录数).CopyTo(h, 8);
        BitConverter.GetBytes(条目长).CopyTo(h, 12);
        BitConverter.GetBytes(写QPC).CopyTo(h, 16);
        BitConverter.GetBytes(50).CopyTo(h, 24);
        BitConverter.GetBytes((int)头FNV(h)).CopyTo(h, 28);
        BitConverter.GetBytes((int)会话ID).CopyTo(h, 40);
        long 奇 = (++_发布号) | 1;
        _va.Write(32, 奇); Thread.MemoryBarrier();
        BitConverter.GetBytes(奇).CopyTo(h, 32);
        _va.WriteArray(0, h, 0, 头长);
        var eb = new byte[条目长];
        for (int i = 0; i < 目录数; i++)
        {
            Array.Clear(eb, 0, 条目长);
            var e = 目录[i];
            var nm = Encoding.UTF8.GetBytes(e.段名);
            Array.Copy(nm, 0, eb, 0, Math.Min(31, nm.Length));
            BitConverter.GetBytes(e.版本).CopyTo(eb, 32);
            eb[34] = e.kind; eb[35] = e.健康;
            BitConverter.GetBytes(e.原因).CopyTo(eb, 36);
            BitConverter.GetBytes(e.提供者).CopyTo(eb, 38);
            BitConverter.GetBytes(e.更新率Hz).CopyTo(eb, 40);
            BitConverter.GetBytes(e.长度B).CopyTo(eb, 44);
            BitConverter.GetBytes(e.布局哈希).CopyTo(eb, 48);
            eb[52] = e.预算类; eb[53] = e.隐私;
            BitConverter.GetBytes(e.槽间隔).CopyTo(eb, 54);
            BitConverter.GetBytes(e.sinceQPC).CopyTo(eb, 56);
            BitConverter.GetBytes(e.时间戳偏移).CopyTo(eb, 64);
            _va.WriteArray(头长 + i * 条目长, eb, 0, 条目长);
        }
        Thread.MemoryBarrier();
        _va.Write(32, 奇 + 1);
        Thread.MemoryBarrier();
        _上次写QPC = 写QPC;
        _健康变 = false;
        if (force) { /* 启动一拍 */ }
    }

    /// <summary>Cap 摘要（健康四态计数如实）。</summary>
    public static string 报()
    {
        if (_坏因 != null) return $"[Cap] 段目录 0 项 ｜ 不可用：{_坏因}";
        int ok = 0, deg = 0, inv = 0, off = 0;
        var 坏 = new List<string>();
        for (int i = 0; i < 目录数; i++)
        {
            switch (目录[i].健康)
            {
                case 健康_ok: ok++; break;
                case 健康_degraded: deg++; break;
                case 健康_invalid: inv++; break;
                default: off++; break;
            }
            if (目录[i].健康 != 健康_ok) 坏.Add($"{简名(目录[i].段名)}={(目录[i].健康 == 健康_invalid ? "invalid" : 目录[i].健康 == 健康_off ? "off" : "degraded")}");
        }
        return $"[Cap] 段目录 {目录数} 项 ｜ 会话ID={会话ID} ｜ 健康: ok={ok} degraded={deg} invalid={inv} off={off}" +
               (坏.Count > 0 ? "（" + string.Join(",", 坏) + "）" : "");
    }

    static string 简名(string n)
    {
        int i = n.LastIndexOf('.');
        return i > 0 ? n.Substring(0, i) : n;
    }
}
