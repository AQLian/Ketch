import Foundation
import CommonCrypto
import Tiercel

// All registry mutations run on the main queue. The system owns network I/O.
private let disk = FileManager.default
private let home = URL(fileURLWithPath: NSHomeDirectory()).resolvingSymlinksInPath()
private func now() -> Int64 { Int64(Date().timeIntervalSince1970 * 1000) }

private struct Problem: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

private func relativePath(_ path: String) throws -> String {
    let url = URL(fileURLWithPath: path).standardizedFileURL.resolvingSymlinksInPath()
    let prefix = home.path + "/"
    guard url.path.hasPrefix(prefix) else { throw Problem("Destination outside app sandbox") }
    let relative = String(url.path.dropFirst(prefix.count))
    guard ["Documents", "Library/Caches", "tmp"].contains(where: {
        relative == $0 || relative.hasPrefix($0 + "/")
    }) else { throw Problem("Use persistentDataPath or temporaryCachePath") }
    return relative
}

// Raw values are the Unity DownloadStatus wire format and existing journal values.
// DEFAULT is a C# parse fallback, never a native transition.
private enum JobStatus: String, Codable {
    case queued = "QUEUED", started = "STARTED", progress = "PROGRESS"
    case paused = "PAUSED", success = "SUCCESS", failed = "FAILED", cancelled = "CANCELLED"
}

private final class Job: Codable {
    var id = 0
    let url: String
    var path: String
    let fileName: String
    let tag: String?
    let metaData: String?
    let headers: [String:String]
    let supportPauseResume: Bool
    let expectedLength: Int64?
    let expectedMd5: String?
    let expectedSha256: String?
    var status: JobStatus = .queued
    // Optional so journals written before attempt accounting still decode.
    var attemptStartBytes: Int64?
    var downloadedBytes: Int64?
    var timeQueued = now()
    var lastModified = now()
    var failureReason = ""
    var total: Int64 = -1
    var progress = 0
    var eTag = ""
    var speedInBytePerMs = 0.0
    var stage = UUID().uuidString
    var directory: URL { home.appendingPathComponent(path, isDirectory: true) }
    var destination: URL { directory.appendingPathComponent(fileName) }

    // Request JSON omits runtime fields. The journal contains both.
    init(_ data: Data) throws {
        struct Request: Decodable {
            let url, path, fileName: String
            let tag, metaData, expectedMd5, expectedSha256: String?
            let headers: [String:String]
            let supportPauseResume: Bool
            let expectedLength: Int64?
        }
        let r = try JSONDecoder().decode(Request.self, from: data)
        guard let remote = URL(string: r.url), let scheme = remote.scheme?.lowercased(),
              ["https","http"].contains(scheme), remote.host != nil,
              !["",".",".."].contains(r.fileName), !r.fileName.contains("/"),
              !r.fileName.contains("\0"), !r.path.contains("\0"), r.path.hasPrefix("/"),
              (r.expectedLength ?? 0) >= 0 else { throw Problem("Invalid download request") }
        for (value, count) in [(r.expectedMd5,32), (r.expectedSha256,64)] {
            if let v = value, !v.isEmpty, (v.count != count || !v.allSatisfy({ $0.isHexDigit })) {
                throw Problem("Invalid digest")
            }
        }
        url = remote.absoluteString
        path = try relativePath(r.path)
        fileName = r.fileName
        headers = r.headers
        tag = r.tag
        metaData = r.metaData
        supportPauseResume = r.supportPauseResume
        expectedLength = r.expectedLength
        expectedMd5 = r.expectedMd5
        expectedSha256 = r.expectedSha256
        total = expectedLength ?? -1
    }

    func snapshot() -> [String:Any] {
        return ["id":id, "url":url, "path":directory.path, "fileName":fileName,
                "tag":tag ?? "", "metaData":metaData ?? "", "status":status.rawValue,
                "downloadedBytes":downloadedBytes ?? 0, "supportPauseResume":supportPauseResume,
                "timeQueued":timeQueued, "lastModified":lastModified, "total":total,
                "progress":progress, "failureReason":failureReason,
                "speedInBytePerMs":speedInBytePerMs, "eTag":eTag]
    }
}

private struct Journal: Codable {
    var nextID = 1
    var jobs: [Job] = []
}

// Compute both requested digests in one bounded-memory pass.
private func verify(_ file: URL, length: Int64?, md5: String?, sha256: String?) throws -> Int64 {
    let attrs = try disk.attributesOfItem(atPath: file.path)
    guard let size = (attrs[.size] as? NSNumber)?.int64Value, length == nil || size == length else {
        throw Problem("Unexpected file length")
    }
    let checkMD5 = !(md5 ?? "").isEmpty
    let checkSHA = !(sha256 ?? "").isEmpty
    if !checkMD5 && !checkSHA { return size }
    guard let stream = InputStream(url: file) else { throw Problem("Cannot open download") }
    stream.open()
    defer { stream.close() }
    var m = CC_MD5_CTX()
    var s = CC_SHA256_CTX()
    CC_MD5_Init(&m)
    CC_SHA256_Init(&s)
    var bytes = [UInt8](repeating: 0, count: 131072)
    while true {
        let n = stream.read(&bytes, maxLength: 131072)
        if n < 0 { throw Problem("Cannot read download") }
        if n == 0 { break }
        if checkMD5 { CC_MD5_Update(&m, bytes, CC_LONG(n)) }
        if checkSHA { CC_SHA256_Update(&s, bytes, CC_LONG(n)) }
    }
    func hex(_ bytes: [UInt8]) -> String { bytes.map { String(format: "%02x", $0) }.joined() }
    if checkMD5 {
        var output = [UInt8](repeating: 0, count: 16)
        CC_MD5_Final(&output, &m)
        guard hex(output) == md5?.lowercased() else { throw Problem("MD5 mismatch") }
    }
    if checkSHA {
        var output = [UInt8](repeating: 0, count: 32)
        CC_SHA256_Final(&output, &s)
        guard hex(output) == sha256?.lowercased() else { throw Problem("SHA256 mismatch") }
    }
    return size
}

@objc(KetchTiercel) final class KetchTiercel: NSObject {
    static let shared = KetchTiercel()
    private let manager: SessionManager
    private let journalURL = home.appendingPathComponent("Library/Application Support/KetchIOS/jobs.json")
    private var state = Journal()
    private var storageError: Error?
    private var verifying = Set<String>()
    private let worker = DispatchQueue(label: "ketch.verify", qos: .utility)

    private override init() {
        var config = SessionConfiguration()
        config.allowsCellularAccess = true
        let timeout = UserDefaults.standard.double(forKey: "KetchIOS.readTimeout")
        config.timeoutIntervalForRequest = timeout > 0 ? timeout : 30
        manager = SessionManager("ketch.v1", configuration: config)
        super.init()
        do {
            try disk.createDirectory(at: journalURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            if disk.fileExists(atPath: journalURL.path) {
                state = try JSONDecoder().decode(Journal.self, from: Data(contentsOf: journalURL))
            }
            // This session is private to Ketch. A crash during clear can leave an orphan.
            let stages = Set(state.jobs.map { $0.stage })
            for task in manager.tasks where !stages.contains(task.fileName) {
                manager.remove(task, completely: true)
            }
            for job in state.jobs {
                if let task = transfer(job) {
                    if job.attemptStartBytes == nil {
                        job.attemptStartBytes = max(0, task.progress.completedUnitCount)
                    }
                    if [JobStatus.success, .cancelled].contains(job.status) {
                        manager.remove(task, completely: true)
                    } else { observe(task, job) }
                } else if [JobStatus.queued, .progress, .started, .paused].contains(job.status) {
                    set(job, .failed, "Transfer missing after restart. Retry required.")
                }
            }
        } catch { storageError = error }
    }

    @objc(handleBackground:) static func handleBackground(_ block: @escaping () -> Void) {
        let service = shared
        service.manager.completionHandler = {
            // Tiercel may have delivered the final file just before this callback.
            for job in service.state.jobs {
                if let task = service.transfer(job) { service.refresh(task, job) }
            }
            block()
        }
    }

    private func save() throws {
        try JSONEncoder().encode(state).write(to: journalURL, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
    }

    private func set(_ job: Job, _ status: JobStatus, _ reason: String = "") {
        guard job.status != status || job.failureReason != reason else { return }
        job.status = status
        job.failureReason = reason
        job.lastModified = now()
        if status != .progress { job.speedInBytePerMs = 0 }
        do { try save() } catch { storageError = error }
    }

    private func transfer(_ job: Job) -> DownloadTask? {
        guard let task = manager.fetchTask(job.url), task.fileName == job.stage else { return nil }
        return task
    }

    private func observe(_ task: DownloadTask, _ job: Job) {
        // Inspect the status on Tiercel's callback queue. It can change before
        // the main queue processes a waiting, suspension or completion callback.
        task.progress(onMainQueue: false) { [weak self, weak job] t in
            let wrote = t.status == .running
            DispatchQueue.main.async {
                if let j = job { self?.refresh(t, j, didWrite: wrote) }
            }
        }
        task.completion(onMainQueue: true) { [weak self, weak job] t in
            if let j = job { self?.refresh(t, j) }
        }
        refresh(task, job)
    }

    private func refresh(_ task: DownloadTask, _ job: Job, didWrite: Bool = false) {
        guard task.fileName == job.stage, ![JobStatus.success, .cancelled].contains(job.status),
              state.jobs.contains(where: { $0 === job }), !verifying.contains(job.stage) else { return }
        let bytes = max(0, task.progress.completedUnitCount)
        job.downloadedBytes = bytes
        if task.progress.totalUnitCount > 0 { job.total = task.progress.totalUnitCount }
        job.progress = Int(max(0, min(99, task.progress.fractionCompleted * 100)))
        job.speedInBytePerMs = 0
        if let tag = task.response?.allHeaderFields.first(where: {
            String(describing: $0.key).lowercased() == "etag"
        })?.value as? String { job.eTag = tag }
        switch task.status {
        case .waiting: set(job, .queued)
        case .running:
            // Running includes connection setup and a resumed task's existing bytes.
            // A real write also covers a server restart below the previous offset.
            let baseline = job.attemptStartBytes ?? bytes
            if bytes < baseline { job.attemptStartBytes = 0 }
            if job.status != .progress {
                set(job, .started)
                if bytes > baseline || (didWrite && bytes > 0) {
                    set(job, .progress)
                }
            }
            if job.status == .progress { job.speedInBytePerMs = Double(task.speed) / 1000 }
        case .suspended: set(job, .paused)
        case .failed: set(job, .failed, task.error?.localizedDescription ?? "Transfer failed")
        case .canceled, .removed: set(job, .cancelled)
        case .succeeded: publish(task, job)
        default: break
        }
    }

    private func publish(_ task: DownloadTask, _ job: Job) {
        let stage = job.stage
        verifying.insert(stage)
        let source = URL(fileURLWithPath: task.filePath)
        let length = job.expectedLength, md5 = job.expectedMd5, sha = job.expectedSha256
        worker.async {
            let result = Result { try verify(source, length: length, md5: md5, sha256: sha) }
            DispatchQueue.main.async {
                self.verifying.remove(stage)
                guard self.state.jobs.contains(where: { $0 === job }),
                      job.stage == stage, job.status != .cancelled else { return }
                do {
                    let size = try result.get()
                    guard try relativePath(job.directory.path) == job.path else { throw Problem("Destination changed") }
                    try disk.createDirectory(at: job.directory, withIntermediateDirectories: true)
                    // Keep Tiercel's staging file until the journal records publication.
                    let temp = job.directory.appendingPathComponent(".ketch-" + stage)
                    try? disk.removeItem(at: temp)
                    try disk.linkItem(at: source, to: temp)
                    guard rename(temp.path, job.destination.path) == 0 else {
                        try? disk.removeItem(at: temp)
                        throw Problem("Cannot publish file")
                    }
                    job.progress = 100
                    job.total = size
                    job.downloadedBytes = size
                    self.set(job, .success)
                } catch {
                    job.stage = UUID().uuidString
                    self.set(job, .failed, error.localizedDescription)
                }
                if self.storageError == nil { self.manager.remove(task, completely: true) }
            }
        }
    }

    private func start(_ job: Job) throws {
        if let task = transfer(job) {
            job.attemptStartBytes = max(0, task.progress.completedUnitCount)
            set(job, .queued)
            manager.start(task, onMainQueue: true) { [weak self, weak job] t in
                if let j = job { self?.refresh(t, j) }
            }
            return
        }
        guard manager.fetchTask(job.url) == nil else { throw Problem("URL already in use or finishing cleanup") }
        job.attemptStartBytes = 0
        job.downloadedBytes = 0
        job.progress = 0
        set(job, .queued)
        guard let task = manager.download(job.url, headers: job.headers, fileName: job.stage) else {
            set(job, .failed, "Cannot create transfer")
            throw Problem(job.failureReason)
        }
        observe(task, job)
    }

    private func enqueue(_ data: Data) throws -> Int {
        let job = try Job(data)
        guard manager.fetchTask(job.url) == nil,
              !state.jobs.contains(where: {
                  $0.destination.path.lowercased() == job.destination.path.lowercased() ||
                  ($0.url == job.url && ![JobStatus.success, .cancelled].contains($0.status))
              }) else { throw Problem("URL or destination already registered. Clear the old record first.") }
        job.id = state.nextID
        state.nextID += 1
        state.jobs.append(job)
        do { try save() } catch { state.jobs.removeLast(); throw error }
        try start(job)
        return job.id
    }

    private func matches(_ job: Job, _ selector: String, _ arg: Any?) -> Bool {
        switch selector {
        case "All": return true
        case "Before": return job.lastModified < ((arg as? NSNumber)?.int64Value ?? 0)
        case "Tag": return (job.tag ?? "") == (arg as? String ?? "")
        case "Tags": return (arg as? [String])?.contains(job.tag ?? "") == true
        case "Status": return job.status.rawValue == (arg as? String)
        case "Statuses": return (arg as? [String])?.contains(job.status.rawValue) == true
        case "Ids": return (arg as? [Int])?.contains(job.id) == true
        case "Id", "": return job.id == (arg as? Int)
        default: return false
        }
    }

    private func control(_ action: String, _ job: Job, _ deleteFile: Bool) throws {
        let task = transfer(job)
        switch action {
        case "pause":
            if job.supportPauseResume, let t = task, !verifying.contains(job.stage) { manager.suspend(t) }
        case "resume":
            if job.status == .paused { try start(job) }
        case "retry":
            if job.status == .failed || job.status == .cancelled { try start(job) }
        case "cancel":
            guard job.status != .success && job.status != .cancelled else { return }
            job.stage = UUID().uuidString
            set(job, .cancelled)
            if let t = task { manager.remove(t, completely: true) }
        case "clear":
            if deleteFile && job.status == .success && disk.fileExists(atPath: job.destination.path) {
                guard try relativePath(job.directory.path) == job.path else { throw Problem("Destination changed") }
                guard unlink(job.destination.path) == 0 else { throw Problem("Cannot delete destination") }
            }
            state.jobs.removeAll { $0 === job }
            do { try save() } catch { state.jobs.append(job); throw error }
            if let t = task { manager.remove(t, completely: true) }
        default: throw Problem("Unknown command")
        }
    }

    func send(_ method: String, _ payload: Data) throws -> String {
        if let error = storageError { throw error }
        if method == "initialize" {
            if let values = try JSONSerialization.jsonObject(with: payload) as? [String:Any],
               let ms = values["readTimeoutMs"] as? Double, ms > 0,
               manager.configuration.timeoutIntervalForRequest != ms / 1000 {
                UserDefaults.standard.set(ms / 1000, forKey: "KetchIOS.readTimeout")
                // Reconfiguring an active manager suspends its transfers.
                if manager.tasks.isEmpty {
                    var config = manager.configuration
                    config.timeoutIntervalForRequest = ms / 1000
                    manager.configuration = config
                }
            }
            return "{}"
        }
        if method == "download" { return "{\"id\":\(try enqueue(payload))}" }
        guard let args = try JSONSerialization.jsonObject(with: payload) as? [Any],
              let action = ["query","clear","pause","resume","retry","cancel"].first(where: { method.hasPrefix($0) })
        else { throw Problem("Invalid command") }
        let selector = String(method.dropFirst(action.count))
        // Reconciliation can change native state without invoking task completion.
        for job in state.jobs where ![JobStatus.success, .cancelled].contains(job.status) {
            if let task = transfer(job) { refresh(task, job) }
        }
        let jobs = state.jobs.filter { matches($0, selector, args.first) }
        if action == "query" {
            if selector == "Id" && jobs.isEmpty { return "null" }
            let items = jobs.map { $0.snapshot() }
            let object: [String:Any] = selector == "Id" ? items[0] : ["items":items]
            return String(decoding: try JSONSerialization.data(withJSONObject: object, options: .sortedKeys), as: UTF8.self)
        }
        for job in jobs { try control(action, job, args.last as? Bool ?? false) }
        return "{}"
    }
}

@_cdecl("KetchIosSend")
public func ketchIosSend(_ method: UnsafePointer<CChar>, _ payload: UnsafePointer<CChar>) -> UnsafeMutablePointer<CChar>? {
    guard Thread.isMainThread else { return strdup("!Call Ketch on the main thread") }
    do {
        let result = try KetchTiercel.shared.send(String(cString: method), Data(bytes: payload, count: strlen(payload)))
        return strdup(result)
    } catch { return strdup("!" + error.localizedDescription) }
}

@_cdecl("KetchIosFree")
public func ketchIosFree(_ ptr: UnsafeMutablePointer<CChar>?) { free(ptr) }
