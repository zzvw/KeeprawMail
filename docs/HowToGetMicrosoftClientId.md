# 如何获取 Microsoft Client ID（Outlook / Hotmail / Microsoft 365）

为了让 Keepraw Mail 能用 OAuth 登录 Outlook.com、Hotmail 和 Microsoft 365 邮箱，需要在 Microsoft Entra 中注册一个桌面应用并取得 Application (client) ID。

凭据不会写进源码，也不会提交到版本库。

## 步骤 1：注册应用

1. 打开 [Microsoft Entra 管理中心](https://entra.microsoft.com/)，进入 **Identity → Applications → App registrations**（或在 Azure Portal 中进入 **Microsoft Entra ID → App registrations**）。
2. 点击 **New registration**。
3. 名称填写 `Keepraw Mail`。
4. **Supported account types** 选择：
   **Accounts in any organizational directory and personal Microsoft accounts**。
   只有选这一项，`/common` 端点才能同时支持个人 Outlook/Hotmail 账号和工作或学校 Microsoft 365 账号。
5. 先不填 Redirect URI，点击 **Register**。

## 步骤 2：配置本机回环回调

1. 打开刚注册的应用，进入 **Authentication**。
2. 点击 **Add a platform**，选择 **Mobile and desktop applications**。
3. 勾选或填写 `http://localhost`。
   - 必须写 `http://localhost`，不要写 `https`，也不要改成 `http://127.0.0.1`。
   - Microsoft 对桌面回环地址允许使用随机端口，所以应用实际回调会是 `http://localhost:<随机端口>/`。
4. 保存。

登录时打开的是**系统默认浏览器**；浏览器访问 Microsoft 登录页时使用浏览器/系统自己的代理设置，Keepraw Mail 无法控制外部浏览器。授权完成后的 `localhost` 回调是本机回环，不经过代理。

## 步骤 3：添加 IMAP/SMTP 权限

1. 在应用页面进入 **API permissions**。
2. 点击 **Add a permission**。
3. 选择 **APIs my organization uses**，搜索并选择 **Office 365 Exchange Online**。
4. 选择 **Delegated permissions**，勾选：
   - `IMAP.AccessAsUser.All`
   - `SMTP.Send`
5. 点击 **Add permissions**。

应用请求授权时会同时请求：

```text
https://outlook.office.com/IMAP.AccessAsUser.All
https://outlook.office.com/SMTP.Send
offline_access openid email profile
```

其中 `offline_access` 用来取得 Refresh Token；`openid email profile` 用来从 ID Token 识别本次登录的是哪个邮箱，防止把授权保存到错误的账号上。邮件收发本身只使用 IMAP/SMTP 两个权限。刷新 Token 时只发送 IMAP/SMTP 和 `offline_access`，不发送 `openid email profile`。

个人 Microsoft 账号登录时由用户直接同意；某些公司或学校租户可能由管理员禁用用户同意，这时会看到 `need_admin_approval` / `AADSTS90094` 一类错误，需要租户管理员批准，应用无法绕过。

## 步骤 4：复制 Client ID

在应用的 **Overview** 页面复制 **Application (client) ID**，格式类似：

```text
12345678-1234-1234-1234-123456789abc
```

桌面应用使用 PKCE，**不需要创建 client secret**。请不要把 secret 当作桌面应用的保护手段；分发出去的桌面程序无法真正保密。

## 步骤 5：在 Keepraw Mail 中配置

### 方式一：本地凭据文件（推荐）

创建或编辑 `%LOCALAPPDATA%\KeeprawMail\oauth.credentials.json`：

```json
{
  "microsoftClientId": "12345678-1234-1234-1234-123456789abc"
}
```

如果同一个文件里已经配置了 Google，保留原有 `clientId` / `clientSecret` 字段，再增加 `microsoftClientId`。

### 方式二：环境变量

```powershell
$env:KEEPRAWMAIL_MICROSOFT_CLIENT_ID = "12345678-1234-1234-1234-123456789abc"
```

环境变量优先级高于凭据文件。程序还识别可选的 `KEEPRAWMAIL_MICROSOFT_CLIENT_SECRET`，但 Microsoft 桌面公开客户端通常不需要也不应配置它。

配置后重新运行 Keepraw Mail，添加账号时选择 `Outlook / Hotmail / Microsoft 365`，点击“使用 Microsoft 登录”。成功后默认使用：

- IMAP：`outlook.office365.com:993`
- SMTP：`smtp.office365.com:587`

> **安全提示**：Client ID 本身不是密码，但仍不应提交进仓库。若把 client secret 或其他私密凭据提交到了公开仓库，应立即在 Entra 中删除并重建。
