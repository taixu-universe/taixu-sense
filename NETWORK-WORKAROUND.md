# 校园网发布/上传受限：诊断与合法解法

> 2026-12-02 实测（本机校园网 + 手机热点）
> 结论：**不是整站封；缺的是可用的账号与上传通道。**

## 1. 实测结果

| 目标 | 校园网 | 手机热点 |
|---|---|---|
| `github.com` / `/login` | 200 | 超时 |
| `github.com/signup` | **403** | 超时 |
| `raw.githubusercontent.com` / `api.github.com` | 200 | 未测 |
| `gitee.com` / `/login` | 200 | 200 |
| `ssh.github.com:443` | **TCP OK** | 未测 |
| 系统代理/PAC/IPv6 | 无代理、无 PAC、GitHub 无 AAAA | — |

含义：

- 校园网能读 GitHub，但**注册页被 403**（平台风控或校园出口 IP 被拒），不是 DNS/整站封锁；
- GitHub 的 **SSH 443** 通，说明有账号后可以用 SSH 推送，绕过被拦的网页上传；
- Gitee 两种网络都通，适合先发；
- 热点对 GitHub 更差（全超时），注册建议换**家庭宽带/另一张卡**，不是热点。

## 2. 推荐路线（按可行性）

### A. 先发 Gitee（现在就能做）

1. `gitee.com` → 注册（手机号）→ 建仓 `taixu-sense`（公开）；
2. 网页上传 zip 解压后的文件；
3. Gitee 用户名给我，我替换 `taixu-universe` 重打 zip；
4. 以后 GitHub 能注册时，Gitee 仓库可导入 GitHub，README 互链。

> 如果 Gitee 网页上传报“文件数/大小超限”：先传根目录，再分 `src/`、`docs/`、`demo/` 三次传。

### B. 拿到 GitHub 账号后，用 SSH 443 推送（绕过网页上传限制）

1. 在**家庭宽带/另一张手机卡**上完成 GitHub 注册（不用热点）；
2. 本机安装 Git（或 GitHub Desktop）；
3. `%USERPROFILE%\.ssh\config` 写：

```
Host github.com
  HostName ssh.github.com
  Port 443
  User git
```

4. 生成密钥并加到 GitHub → Settings → SSH keys；
5. 测试：`ssh -T git@github.com`（会走 443）；
6. push：`git push -u origin main`。

> 这条只解决“有账号后的上传/推送”；账号注册仍需换网络。

### C. 让校园网中心开合法出口

- 问网络中心：是否有**国际出口代理/白名单/教育网出口**，能否把 `github.com`、`codeload.github.com`、`objects.githubusercontent.com` 加白；
- 有代理时，浏览器/Git 配代理即可；**不要用不明 VPN 绕校园网**，违反校规且账号风险高。

### D. 找人代建/导入

- 让已有 GitHub 账号的同学/同事建仓，把你加成 collaborator；
- 或先 Gitee，之后用 GitHub “Import repository”从 Gitee 导入。

## 3. 不建议

- 用免费/不明 VPN 注册 GitHub：可能触发风控、泄露密码、违反校规；
- 把账号密码交给别人；
- 在公共电脑保存 token/SSH 私钥；
- 把未脱敏的屏幕/音频数据传到任何平台。

## 4. 我能替你做的

- Gitee-first 包/链接替换（给我 Gitee 用户名）；
- 写好 `~/.ssh/config` 和 Git 初始化步骤（等你 GitHub 账号可用）；
- 把 zip 拆成适合网页上传的小包；
- 继续 v2 E2 收口，不受网络影响。
