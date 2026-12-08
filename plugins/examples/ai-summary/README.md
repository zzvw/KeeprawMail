# AI 邮件摘要示例插件

这个目录是 KeeprawMail 的示例插件。它是独立进程，不是主程序的一部分；主程序不内置任何 AI 请求、提示词、接口地址或密钥。

构建：

```powershell
dotnet publish plugins/examples/ai-summary/AiSummaryPlugin.csproj -c Release -r win-x64 --self-contained true
```

把发布输出目录整理成下面的结构后在设置页选择这个文件夹安装：

```text
plugin.json
ai-summary.exe
<dotnet 自包含发布带出的其它文件>
```

第一版入口必须叫 `ai-summary.exe` 并和 `plugin.json` 放在同一个文件夹。插件自己的缓存只能写进主程序提供的 `data` 工作目录。

使用步骤：

1. 在设置页安装插件；权限默认仍然全部拒绝。
2. 填写完整的 AI 接口地址、模型名和 API Key。API Key 存入 KeeprawMail 现有加密凭据存储，界面不回显完整值。
3. 明确授予 `mail.body.read`（可以限定账号）和 `network.fetch`（必须是完全相同的接口 URL）。
4. 打开一封已经完整下载的邮件，点击“总结此邮件”。

插件发送的是 OpenAI chat completions 形状的一段 JSON。主程序只在请求头里替换 `{{secret:apiKey}}`，不会把 API Key 放进 URL，也不会把密钥返回给插件。
