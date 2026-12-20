# Ketch Unity 的 iOS 下载方案

**选型已确定，运行时尚未接入。** iOS 选用 [Tiercel](https://github.com/Danie1s/Tiercel) 替代原计划的 Unity Technologies BackgroundDownload。两者不同时管理同一下载。Android 继续使用 Ketch，Windows 保留 HttpClient 和 UnityWebRequest 的设计。业务层沿用 [KetchClient](Assets/Ketch/Runtime/KetchClient.cs)。

## 集成边界

- Xcode 导出时通过 Swift Package Manager 将 Tiercel 链接到编译桥接代码的 UnityFramework target。上游 [Package.swift](https://github.com/Danie1s/Tiercel/blob/master/Package.swift) 声明 iOS 12+ 和 Swift 5。正式接入时锁定经过验证的上游版本并保留 MIT 许可。
- Unity 通过 DllImport("__Internal") 调用 C 接口，由 Swift 适配层持有长期存活的 SessionManager。使用稳定、应用内唯一的 identifier，例如 Bundle ID 加 .ketch.v1。启动时恢复同一会话，先核对已有任务，再开放新提交。
- 将 AppDelegate 的 application(_:handleEventsForBackgroundURLSession:completionHandler:) 按 identifier 分发给对应 manager.completionHandler。保留其他插件的回调链。Unity 尚未启动或已挂起时由原生层处理事件并保存结果，恢复前台后再向 C# 主线程发送快照。
- Tiercel 保存传输状态和 resume data。适配层只补充业务映射，包括稳定的整数 ID、URL、相对目标路径、tag、业务元数据、预期长度和摘要。重启时重新定位沙盒路径。不要把临时的 URLSession taskIdentifier 当成业务 ID。

## 接口约定

| KetchClient | iOS 适配行为 |
| --- | --- |
| DownloadAsync | 登记目标路径和业务 ID，调用 manager.download(url, headers:fileName:) 并检查返回值。返回 ID 表示受理成功。 |
| Pause / Resume | 调用 suspend(task) / start(task)，按实际状态更新快照。续传数据不可用时允许重下。 |
| Cancel / Retry | 取消后保留业务记录。重试前重新核对 URL、版本和目标路径，防止旧任务回调覆盖新结果。 |
| Clear | 调用 remove，区分清除记录、丢弃临时数据和删除已发布文件。保留文件时不得误删最终路径。 |
| Query / SubscribeAll | 汇总恢复后的原生任务与业务记录，提供初始快照和后续状态变化。按业务 ID 处理 tag 和批量命令。 |
| ContentLengthAsync / ContentValidAsync | 保留显式探测接口。业务已提供长度时，适配层不额外发 HEAD。用抓包确认底层实际请求。 |

## 防止任务串写和重复下载

[SessionManager.download](https://github.com/Danie1s/Tiercel/blob/master/Sources/General/SessionManager.swift) 会按 URL 查找已有任务，并可能更新其请求头和文件名。同一会话中，相同 URL 对应不同目标或不同鉴权信息时，首版拒绝冲突请求。对正在写入的同一目标也拒绝重复提交。签名 URL 更新时先解除旧任务关联，不能假定旧 resume data 可移植。

完整资源复用由跨平台资源层负责。提交前比较清单版本、本地记录、文件存在性和长度。版本不可信时校验文件摘要。Unity Hash128 只用作版本标识。LZ4 AssetBundle 保留原始字节，下载到临时位置后按需校验长度及 MD5 / SHA256，通过后原子发布并记录版本，随后才报告 SUCCESS。发布失败时保留原有可用文件。

## iOS 真机验收

1. 使用支持 Range 和强 ETag 的固定测试文件，记录初次下载、暂停、恢复时的请求头和响应码，核对最终 SHA256。更换 ETag 后验证不会拼接新旧内容。
2. 下载中锁屏并切后台，确认完成事件在 Unity 挂起时可处理。分别验证系统终止后重建会话、用户强退后手动重开。用户强退后不承诺后台继续传输。
3. 重开后按原业务 ID 查询任务，检查重复提交、相同 URL 不同路径、签名 URL 过期和取消后重试。
4. 验证清记录保留文件、校验失败保留旧版、磁盘不足以及资源层缓存命中时无下载请求。
5. 在 Unity 2021.3 的 IL2CPP 导出工程执行干净构建，检查 Swift 链接、后台事件只完成一次、Android 和 Windows 路径未受影响。
