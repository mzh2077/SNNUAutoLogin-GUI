import Foundation

/// 界面启动时如果后台没在跑，尝试拉起随应用打包的后台可执行文件。
/// 后台自己会抢 agent.lock，重复启动会立即退出，不会起两个实例。
public enum AgentLauncher {
    public static func candidateExecutables() -> [String] {
        var candidates: [String] = []
        if let override = ProcessInfo.processInfo.environment["SNNUAUTOLOGIN_AGENT"], !override.isEmpty {
            candidates.append(override)
        }
        if let resources = Bundle.main.resourceURL {
            candidates.append(resources.appendingPathComponent("agent/snnuautologin").path)
        }
        if let executable = Bundle.main.executableURL {
            let directory = executable.deletingLastPathComponent()
            candidates.append(directory.appendingPathComponent("snnuautologin-agent").path)
            candidates.append(directory.appendingPathComponent("snnuautologin").path)
        }
        return candidates
    }

    @discardableResult
    public static func launchIfNeeded() -> Bool {
        let directory = AgentPaths.appDirectory
        try? FileManager.default.createDirectory(
            at: directory, withIntermediateDirectories: true,
            attributes: [.posixPermissions: 0o700])

        for path in candidateExecutables() where FileManager.default.isExecutableFile(atPath: path) {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: path)
            process.arguments = ["agent"]
            let logURL = directory.appendingPathComponent("agent.log")
            if !FileManager.default.fileExists(atPath: logURL.path) {
                FileManager.default.createFile(
                    atPath: logURL.path, contents: nil,
                    attributes: [.posixPermissions: 0o600])
            }
            if let handle = try? FileHandle(forWritingTo: logURL) {
                handle.seekToEndOfFile()
                process.standardOutput = handle
                process.standardError = handle
            }
            do {
                try process.run()
                return true
            } catch {
                continue
            }
        }
        return false
    }
}
