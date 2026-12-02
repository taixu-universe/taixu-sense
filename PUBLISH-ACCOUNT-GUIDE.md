# 账号注册与网页发布指南（不需要 Git）

> 目标：你没有 GitHub/Gitee 账号，也能在 15 分钟内把 v44.7 开源包公开。
> 结论：**先注册能访问的平台；GitHub 注册被 403 时，先用 Gitee，GitHub 换网络后镜像。**

## 0. 先看网络：GitHub signup 可能被当前出口拒绝

本机实测（2026-12-02，校园网）：

- `https://github.com` / `/login` / `raw.githubusercontent.com` / `api.github.com`：**200**
- `https://github.com/signup`：**403**（注册入口被拒，登录页正常）
- `https://gitee.com` / `/login`：**200**；`/signup` 405 是请求方法限制，不是封禁

含义：**不是整站封，是注册页被当前 IP/网络风控**。处理顺序：

1. 先试 Gitee（国内可达，通常能注册）；
2. GitHub 换手机热点/家里宽带再试；仍 403 就是平台侧风控/地区限制，不要用不明 VPN 绕校园网；
3. 也可让已有 GitHub 账号的人帮你建仓/导入，再把协作者权限给你。

## 1. 为什么必须有账号

- “开源”= 代码放在公开托管平台，别人能访问/下载/提 issue；
- GitHub/Gitee 都要求账号（邮箱/手机号验证）；
- 没有账号也可以先把包放网盘，但那不叫“发布”，也没有 issue/Release/搜索入口。

## 2. 注册 Gitee（国内优先，约 5 分钟）

1. 打开 https://gitee.com/
2. 右上角 **注册**（手机号/邮箱）
3. 用户名建议 `taixu-universe` 或 `taixu-sense`
4. 完成验证；登录

> 如果 Gitee 也提示受限：换手机 App/微信登录，或退到 GitCode/AtomGit；但全球受众最终仍要 GitHub。

## 3. 建仓库（Gitee 或 GitHub，约 1 分钟）

1. 右上角 `+` → **新建仓库**
2. 仓库名：`taixu-sense`
3. 描述：`A 50 Hz raw screen + audio sensor for desktop agents — no OCR, no labels, just physics.`
4. 选 **公开**
5. **不要**勾“使用 Readme 初始化”（我们有自己的 README）
6. 创建

## 4. 网页上传（不需要 Git）

1. 把 `E:\感官实现\过程\开源-v44.7-20261202.zip` 解压到一个空文件夹；
2. 在仓库页面点 **上传文件**；
3. 把解压后的**所有文件和文件夹**拖进去（`src/`、`demo/`、`docs/`、`LICENSE`、`README.md` 等）；
4. Commit message：`v44.7 open-source package`
5. 提交。

> 如果网页一次拖太多失败：先传根目录文件，再分次传 `src/`、`docs/`、`demo/`。
> 不要上传：`out/`、`src/bin/`、`src/obj/`、`demo-out/`、任何屏幕/音频数据、第三方 DLL、NVIDIA DLL。

## 5. 发 Release（Gitee/GitHub 都有，约 2 分钟）

1. 仓库右侧 **发行版/Releases** → **新建**
2. Tag：`v44.7`；Title：`Taixu Sense v44.7 — research prototype`
3. 描述：复制 `RELEASE-NOTES-v44.7.md` 内容
4. 附件：上传 `开源-v44.7-20261202.zip`
5. 发布。

## 6. 仓库设置（建议）

- About → 填 Description + 网站（可空）+ Topics：
  `desktop-sensing`, `computer-use`, `active-perception`, `screen-capture`, `wasapi`, `dxgi`, `nvidia`, `agi`
- Settings → Features：Issues 开、Discussions 开（Gitee 对应“任务/讨论”）
- 把 `SECURITY.md` 里的 `[security@example.com]` 换成你的邮箱，或写“用平台安全公告”。

## 7. 替换链接（把 `taixu-universe` 换成你的用户名）

需要改：

- `README.md`：仓库链接
- `CITATION.cff`：`repository-code` / `url`
- `TECHNICAL-REPORT.md`：citation URL
- `LAUNCH/README.md`：链接占位

可以用网页直接编辑，或本地批量替换后再 commit。

## 8. GitHub 镜像（等能注册/能访问后）

1. https://github.com/signup（换网络再试）
2. 新建仓库 `taixu-sense`
3. GitHub 仓库页 → **Import repository**，填 Gitee 仓库 URL；或同样网页上传
4. README 顶部加两行：
   - GitHub: `https://github.com/taixu-universe/taixu-sense`
   - Gitee: `https://gitee.com/taixu-universe/taixu-sense`

## 9. 发布后第一周

- 发 Show HN / 知乎 / 掘金 / V2EX（文案在 `LAUNCH/README.md`）
- 录 3 分钟 B 站/YouTube demo
- 把 `LAUNCH/README.md` 里的 `<link>` 换成真实仓库/Release 链接
- 有人提 issue 时，先问“系统/GPU/屏幕/是否同款”，再复现

## 10. 你只需要回我两件事

1. 你注册的 **Gitee 或 GitHub 用户名**（例如 `taixu-universe`）；
2. 先发 Gitee 还是等 GitHub。

我拿到用户名后，把包里所有 `taixu-universe` 替换成你的，重新打 zip；你按上面 4/5 步上传即可。
