import AppKit
import Foundation
import Observation

@Observable
@MainActor
final class RepoDropStore {
    var status: RepoStatusSummary?
    var packages: [RepoPackageEntry] = []
    var sources: [SyncSourceConfig] = []
    var lastSyncResult: SyncRunResult?
    var serverLogs: [String] = []

    var isServerRunning = false
    var isSyncing = false
    var statusBanner: String?
    var statusIsError = false
    var customRepoPath: String = UserDefaults.standard.string(forKey: "RepoDrop.RepoPath") ?? ""

    private let cli = CliBridge()
    private let decoder: JSONDecoder = {
        let d = JSONDecoder()
        return d
    }()

    var effectiveRepoPath: String? {
        customRepoPath.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            ? nil
            : customRepoPath.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func refreshAll() async {
        do {
            async let stOut = cli.run(args: ["status", "--json"], repoPath: effectiveRepoPath)
            async let pkgOut = cli.run(args: ["list", "--json"], repoPath: effectiveRepoPath)
            async let srcOut = cli.run(args: ["source", "list", "--json"], repoPath: effectiveRepoPath)

            let (st, pkg, src) = try await (stOut, pkgOut, srcOut)
            if st.exitCode == 0, let data = st.stdout.data(using: .utf8) {
                status = try decoder.decode(RepoStatusSummary.self, from: data)
            }
            if pkg.exitCode == 0, let data = pkg.stdout.data(using: .utf8) {
                packages = try decoder.decode([RepoPackageEntry].self, from: data)
            }
            if src.exitCode == 0, let data = src.stdout.data(using: .utf8) {
                sources = try decoder.decode([SyncSourceConfig].self, from: data)
            }
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func toggleServer() {
        if isServerRunning {
            stopServer()
        } else {
            startServer()
        }
    }

    func startServer() {
        do {
            try cli.startServer(
                repoPath: effectiveRepoPath,
                port: status?.port,
                onLog: { line in
                    Task { @MainActor [weak self] in
                        self?.appendLog(line)
                    }
                },
                onExit: { code in
                    Task { @MainActor [weak self] in
                        self?.isServerRunning = false
                        self?.appendLog("Server exited with code \(code)")
                    }
                }
            )
            isServerRunning = true
            setBanner("Máy chủ APT đang chạy tại \(status?.lanUrl ?? "LAN")", isError: false)
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func stopServer() {
        cli.stopServer()
        isServerRunning = false
        setBanner("Đã dừng máy chủ APT.", isError: false)
    }

    func shutdown() {
        cli.stopServer()
    }

    func importFiles(_ urls: [URL]) async {
        let paths = urls
            .map(\.path)
            .filter { $0.lowercased().hasSuffix(".deb") || $0.lowercased().hasSuffix(".ipa") }
        guard !paths.isEmpty else {
            setBanner("Chỉ hỗ trợ tệp .deb hoặc .ipa.", isError: true)
            return
        }

        do {
            let out = try await cli.run(args: ["add"] + paths, repoPath: effectiveRepoPath)
            if out.exitCode != 0 {
                setBanner(out.stderr.isEmpty ? out.stdout : out.stderr, isError: true)
            } else {
                setBanner("Đã thêm \(paths.count) tệp vào kho.", isError: false)
            }
            await refreshAll()
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func addDriveLink(url: String, name: String, version: String) async {
        var args = ["add-drive", url.trimmingCharacters(in: .whitespacesAndNewlines)]
        if !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            args.append(contentsOf: ["--name", name.trimmingCharacters(in: .whitespacesAndNewlines)])
        }
        if !version.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            args.append(contentsOf: ["--ver", version.trimmingCharacters(in: .whitespacesAndNewlines)])
        }
        do {
            let out = try await cli.run(args: args, repoPath: effectiveRepoPath)
            if out.exitCode != 0 {
                setBanner(out.stderr.isEmpty ? out.stdout : out.stderr, isError: true)
            } else {
                setBanner("Đã thêm IPA cài nóng từ liên kết.", isError: false)
            }
            await refreshAll()
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func togglePackage(_ pkg: RepoPackageEntry, enabled: Bool) async {
        let cmd = enabled ? "enable" : "disable"
        _ = try? await cli.run(args: [cmd, pkg.fileName], repoPath: effectiveRepoPath)
        await refreshAll()
    }

    func removePackage(_ pkg: RepoPackageEntry) async {
        _ = try? await cli.run(args: ["remove", pkg.fileName], repoPath: effectiveRepoPath)
        await refreshAll()
    }

    func addEcosystemSources() async {
        let repos = [
            "trungduc22/BackThread",
            "trungduc22/LiteChat",
            "trungduc22/JetSlim",
            "trungduc22/OmniPush"
        ]
        for repo in repos {
            let name = String(repo.split(separator: "/").last ?? Substring(repo))
            _ = try? await cli.run(args: ["source", "add", "github", repo, "--name", name, "--prefer", "deb"], repoPath: effectiveRepoPath)
        }
        setBanner("Đã thêm 4 repo hệ sinh thái.", isError: false)
        await refreshAll()
    }

    func addGitHubSource(repo: String, name: String, token: String, prefer: String, pattern: String, actions: Bool, prerelease: Bool) async {
        var args = ["source", "add", "github", repo, "--prefer", prefer]
        if !name.isEmpty { args.append(contentsOf: ["--name", name]) }
        if !token.isEmpty { args.append(contentsOf: ["--token", token]) }
        if !pattern.isEmpty { args.append(contentsOf: ["--pattern", pattern]) }
        if actions { args.append("--actions") }
        if prerelease { args.append("--prerelease") }

        do {
            let out = try await cli.run(args: args, repoPath: effectiveRepoPath)
            if out.exitCode != 0 {
                setBanner(out.stderr.isEmpty ? out.stdout : out.stderr, isError: true)
            } else {
                setBanner("Đã lưu nguồn GitHub \(repo).", isError: false)
            }
            await refreshAll()
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func addDriveSource(name: String, folderId: String, fileId: String, apiKey: String, oauthToken: String, pattern: String) async {
        var args = ["source", "add", "gdrive", "--prefer", "deb"]
        if !name.isEmpty { args.append(contentsOf: ["--name", name]) }
        if !folderId.isEmpty { args.append(contentsOf: ["--folder", folderId]) }
        if !fileId.isEmpty { args.append(contentsOf: ["--file", fileId]) }
        if !apiKey.isEmpty { args.append(contentsOf: ["--api-key", apiKey]) }
        if !oauthToken.isEmpty { args.append(contentsOf: ["--oauth-token", oauthToken]) }
        if !pattern.isEmpty { args.append(contentsOf: ["--pattern", pattern]) }

        do {
            let out = try await cli.run(args: args, repoPath: effectiveRepoPath)
            if out.exitCode != 0 {
                setBanner(out.stderr.isEmpty ? out.stdout : out.stderr, isError: true)
            } else {
                setBanner("Đã lưu nguồn Google Drive API.", isError: false)
            }
            await refreshAll()
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func removeSource(_ id: String) async {
        _ = try? await cli.run(args: ["source", "remove", id], repoPath: effectiveRepoPath)
        await refreshAll()
    }

    func syncSources(selector: String? = nil) async {
        isSyncing = true
        defer { isSyncing = false }

        var args = ["sync", "--json"]
        if let selector, !selector.isEmpty {
            args.insert(selector, at: 1)
        }
        do {
            let out = try await cli.run(args: args, repoPath: effectiveRepoPath)
            if let data = out.stdout.data(using: .utf8),
               let parsed = try? decoder.decode(SyncRunResult.self, from: data) {
                lastSyncResult = parsed
                let msg = "Đồng bộ \(parsed.sourcesProcessed) nguồn: +\(parsed.addedCount) thêm, ~\(parsed.updatedCount) cập nhật, =\(parsed.skippedCount) giữ nguyên"
                setBanner(msg, isError: !parsed.errors.isEmpty)
            } else if out.exitCode != 0 {
                setBanner(out.stderr.isEmpty ? out.stdout : out.stderr, isError: true)
            }
            await refreshAll()
        } catch {
            setBanner(error.localizedDescription, isError: true)
        }
    }

    func saveSettings(label: String, port: Int, repoPath: String) async {
        customRepoPath = repoPath
        UserDefaults.standard.set(repoPath, forKey: "RepoDrop.RepoPath")
        let wasRunning = isServerRunning
        if wasRunning { stopServer() }

        _ = try? await cli.run(
            args: ["config", "set", "--origin", label, "--label", label, "--port", String(port)],
            repoPath: effectiveRepoPath
        )
        await refreshAll()
        if wasRunning { startServer() }
        setBanner("Đã cập nhật cấu hình kho.", isError: false)
    }

    func copyLanUrl() {
        guard let url = status?.lanUrl else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(url, forType: .string)
        setBanner("Đã sao chép: \(url)", isError: false)
    }

    func openRepoFolder() {
        guard let path = status?.repoPath else { return }
        NSWorkspace.shared.open(URL(fileURLWithPath: path))
    }

    private func appendLog(_ line: String) {
        serverLogs.append(line)
        if serverLogs.count > 120 {
            serverLogs.removeFirst(serverLogs.count - 120)
        }
    }

    private func setBanner(_ message: String, isError: Bool) {
        statusBanner = message
        statusIsError = isError
    }
}
