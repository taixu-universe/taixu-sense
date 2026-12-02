# 发布执行清单（lead 视角）

> 目标：验证 + 找人 + 名气（为 v2 铺路）+ 一点商业。不是“发产品”。

## 0. 定稿前（1–2 天）

- [ ] 填 `LICENSE`/`NOTICE` 的版权署名；确认 Apache-2.0
- [ ] 填 `CITATION.cff`/README 的仓库地址、作者
- [ ] `./build.ps1 -SourceDir .\src -OutDir .\out` 成功；记录构建环境/警告
- [ ] 生成 `out` 的 SHA256，写入 `HASHES.md`/Release notes
- [ ] 跑一次 `demo/capture_last5.ps1`，确认 5 分钟能出 `last5.csv`
- [ ] 检查仓库无 `E:\`/`D:\` 路径、无个人数据、无第三方 DLL、无 NVIDIA DLL
- [ ] 生成 SBOM（CycloneDX/SPDX）与 `THIRD_PARTY_NOTICES` 最终版

## 1. 第 1 周：立住主仓

- [ ] GitHub 建仓 `taixu-sense`，push `src/` + 文档 + demo
- [ ] Gitee 镜像（同一 commit）
- [ ] GitHub Release v44.7：源码 zip + 二进制 zip + SHA256SUMS + NOTICE
- [ ] arXiv 提交 `TECHNICAL-REPORT.md`（cs.CV/cs.AI/cs.HC）
- [ ] B 站/YouTube 3 分钟 demo（脚本见下）
- [ ] 知乎/掘金/V2EX 长文（设计取舍 + 失败 + 求对抗复核）

## 2. 第 2 周：英文曝光

- [ ] Show HN（标题/正文见下；工作日早上 PT）
- [ ] X/LinkedIn 短帖 + 15s 视频
- [ ] Reddit：r/MachineLearning、r/LocalLLaMA、r/computervision（先读 rules，分开发）
- [ ] Papers with Code 挂 arXiv/代码
- [ ] 机器之心/量子位 提交项目介绍

## 3. 第 3 周：找人与验证

- [ ] GitHub Discussions 开“求对抗复核”“接入问题”两个分类
- [ ] 联系 computer-use/agent 项目（browser-use/Open Interpreter/LangChain 等）Discord/issue，提供“传感器层”而非广告
- [ ] NVIDIA Developer Forums / DirectX Discord：发 DDA/NVOF/WASAPI 实现细节
- [ ] 给复现者/挑错者公开致谢（CONTRIBUTORS/Release notes）

## 4. 后续：商业与 v2

- [ ] Sponsors/Open Collective/爱发电（有人用再开）
- [ ] v2 设计/RFC 单独发；v44.7 保持 frozen
- [ ] v2 SDK 成熟后再发 NuGet/PyPI
- [ ] 商业支持/咨询/企业版，不 cripple v44.7

## 标题/文案

### 一句话

**给桌面 agent 的 50Hz 原始传感器层——不要 OCR、不要标签，只要物理量。**  
A 50 Hz raw screen + audio sensor for desktop agents — no OCR, no labels, just physics.

### Show HN

**Title:** Show HN: Taixu Sense – a 50 Hz raw screen/audio sensor for desktop agents

**Body:**
I built a Windows sensor layer for computer-use/desktop agents. Instead of screenshots + OCR, it exposes a continuous 50 Hz stream of physical measurements (luminance, color, motion/optical flow, loudness, spectral bands, events, window geometry) plus raw detail pixels through shared memory. It deliberately has no semantics, no labels, no prediction, no actuators. NaN means "not measured." It's Windows/NVIDIA-heavy and a research prototype, not a product. I'm looking for adversarial review and people who actually build desktop agents. Repo: <link>. Technical report: <link>.

### 知乎/掘金标题

**《我给桌面 agent 造了一个“不给语义”的传感器层：50Hz、178 列、10 秒环》**

开头：所有人都在给 agent 加 OCR/视觉大模型；我反过来，做一个只给物理量、不给结论的层。为什么、怎么测、哪里失败。

### B 站 3 分钟脚本

1. 0–15s：桌面正常操作 → 旁白“agent 看到的不是截图，是 50Hz 物理流”；
2. 15–45s：展示 178 列/运动/流/音频 RMS 可视化；
3. 45–75s：主动央凹：上层请求“看这里”，Patch3 1:1 像素回来；
4. 75–105s：失败/限制：HDR INVALID、44.6fps、多屏未测；
5. 105–150s：为什么不做语义；开源/求复核；GitHub 链接。

## 成功指标（不看 star）

- 有人 5–10 分钟跑出 `last5.csv`；
- 有可复现 issue/对抗复核；
- 有 computer-use/主动感知团队来问接入；
- 有 Windows 图形/音频工程师贡献；
- v2 早期用户从这批人里来。
