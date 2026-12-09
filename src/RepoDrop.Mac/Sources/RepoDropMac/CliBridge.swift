import Foundation

struct CliCommandOutput: Sendable {
    let exitCode: Int32
    let stdout: String
    let stderr: String
}

enum CliBridgeError: LocalizedError {
    case binaryNotFound
    case commandFailed(String)

    var errorDescription: String? {
        switch self {
        case .binaryNotFound:
            return "Không tìm thấy binary repodrop bên trong RepoDrop.app/Contents/MacOS/."
        case .commandFailed(let msg):
            return msg
        }
    }
}

final class CliBridge {
    private var serverProcess: Process?
    private let lock = NSLock()

    static func resolveCliURL() -> URL? {
        if let execDir = Bundle.main.executableURL?.deletingLastPathComponent() {
            let bundled = execDir.appendingPathComponent("repodrop")
            if FileManager.default.isExecutableFile(atPath: bundled.path) {
                return bundled
            }
        }
        let candidates = [
            "/usr/local/bin/repodrop",
            "/opt/homebrew/bin/repodrop"
        ]
        for path in candidates where FileManager.default.isExecutableFile(atPath: path) {
            return URL(fileURLWithPath: path)
        }
        return nil
    }

    func run(args: [String], repoPath: String?) async throws -> CliCommandOutput {
        guard let cliUrl = Self.resolveCliURL() else {
            throw CliBridgeError.binaryNotFound
        }

        return try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let proc = Process()
                proc.executableURL = cliUrl
                var fullArgs: [String] = []
                if let repoPath, !repoPath.isEmpty {
                    fullArgs.append(contentsOf: ["--repo", repoPath])
                }
                fullArgs.append(contentsOf: args)
                proc.arguments = fullArgs

                let outPipe = Pipe()
                let errPipe = Pipe()
                proc.standardOutput = outPipe
                proc.standardError = errPipe

                do {
                    try proc.run()
                    let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
                    let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
                    proc.waitUntilExit()
                    let stdout = String(data: outData, encoding: .utf8) ?? ""
                    let stderr = String(data: errData, encoding: .utf8) ?? ""
                    continuation.resume(returning: CliCommandOutput(
                        exitCode: proc.terminationStatus,
                        stdout: stdout,
                        stderr: stderr
                    ))
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    func startServer(
        repoPath: String?,
        port: Int?,
        onLog: @escaping @Sendable (String) -> Void,
        onExit: @escaping @Sendable (Int32) -> Void
    ) throws {
        guard let cliUrl = Self.resolveCliURL() else {
            throw CliBridgeError.binaryNotFound
        }

        stopServer()

        let proc = Process()
        proc.executableURL = cliUrl
        var fullArgs: [String] = []
        if let repoPath, !repoPath.isEmpty {
            fullArgs.append(contentsOf: ["--repo", repoPath])
        }
        fullArgs.append(contentsOf: ["serve", "--no-qr"])
        if let port, port > 0 {
            fullArgs.append(contentsOf: ["--port", String(port)])
        }
        proc.arguments = fullArgs

        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = errPipe

        outPipe.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableData
            guard !data.isEmpty, let text = String(data: data, encoding: .utf8) else { return }
            for line in text.split(whereSeparator: \.isNewline) {
                onLog(String(line))
            }
        }
        errPipe.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableData
            guard !data.isEmpty, let text = String(data: data, encoding: .utf8) else { return }
            for line in text.split(whereSeparator: \.isNewline) {
                onLog("[ERR] " + String(line))
            }
        }

        proc.terminationHandler = { p in
            outPipe.fileHandleForReading.readabilityHandler = nil
            errPipe.fileHandleForReading.readabilityHandler = nil
            onExit(p.terminationStatus)
        }

        try proc.run()
        lock.lock()
        serverProcess = proc
        lock.unlock()
    }

    func stopServer() {
        lock.lock()
        let proc = serverProcess
        serverProcess = nil
        lock.unlock()

        guard let proc, proc.isRunning else { return }
        proc.terminate()
    }

    deinit {
        stopServer()
    }
}
