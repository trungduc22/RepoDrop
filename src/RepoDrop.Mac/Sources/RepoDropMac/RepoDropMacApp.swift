import AppKit
import SwiftUI
import UniformTypeIdentifiers

enum MacTab: String, CaseIterable, Identifiable {
    case repo = "Kho ứng dụng"
    case sync = "Đồng bộ"
    case settings = "Cài đặt"

    var id: String { rawValue }
    var icon: String {
        switch self {
        case .repo: return "shippingbox"
        case .sync: return "arrow.triangle.2.circlepath"
        case .settings: return "gearshape"
        }
    }
}

@main
struct RepoDropMacApp: App {
    @State private var store = RepoDropStore()
    @Environment(\.openWindow) private var openWindow

    var body: some Scene {
        Window("RepoDrop", id: "main") {
            MainContentView(store: store)
                .frame(minWidth: 820, minHeight: 560)
                .task {
                    await store.refreshAll()
                }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
                    store.shutdown()
                }
        }
        .defaultSize(width: 960, height: 640)

        MenuBarExtra {
            VStack(alignment: .leading, spacing: 6) {
                Text(store.isServerRunning ? "APT Server: Đang chạy" : "APT Server: Đã dừng")
                    .font(.headline)
                if let url = store.status?.lanUrl {
                    Text(url).font(.caption).foregroundStyle(.secondary)
                }
                Divider()
                Button(store.isServerRunning ? "Tắt máy chủ" : "Bật máy chủ") {
                    store.toggleServer()
                }
                Button("Đồng bộ nguồn ngay") {
                    Task { await store.syncSources() }
                }
                .disabled(store.isSyncing)
                Button("Sao chép URL Cydia/Sileo") {
                    store.copyLanUrl()
                }
                Divider()
                Button("Mở cửa sổ chính") {
                    NSApp.activate(ignoringOtherApps: true)
                    openWindow(id: "main")
                }
                Button("Thoát RepoDrop") {
                    store.shutdown()
                    NSApp.terminate(nil)
                }
            }
            .padding(8)
        } label: {
            Label("RepoDrop", systemImage: store.isServerRunning ? "shippingbox.fill" : "shippingbox")
        }
    }
}

struct MainContentView: View {
    @Bindable var store: RepoDropStore
    @State private var selectedTab: MacTab = .repo
    @State private var showQrSheet = false
    @State private var showDriveLinkSheet = false

    var body: some View {
        NavigationSplitView {
            List(MacTab.allCases, selection: $selectedTab) { tab in
                Label(tab.rawValue, systemImage: tab.icon)
                    .tag(tab)
            }
            .navigationSplitViewColumnWidth(min: 170, ideal: 190)
        } detail: {
            VStack(spacing: 0) {
                if let banner = store.statusBanner {
                    HStack {
                        Image(systemName: store.statusIsError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                            .foregroundStyle(store.statusIsError ? .orange : .green)
                        Text(banner).font(.callout)
                        Spacer()
                        Button("Đóng") { store.statusBanner = nil }
                            .buttonStyle(.borderless)
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 8)
                    .background(.quaternary.opacity(0.4))
                }

                switch selectedTab {
                case .repo:
                    RepoDetailView(store: store, showQrSheet: $showQrSheet, showDriveLinkSheet: $showDriveLinkSheet)
                case .sync:
                    SyncDetailView(store: store)
                case .settings:
                    SettingsDetailView(store: store)
                }
            }
        }
        .sheet(isPresented: $showQrSheet) {
            QrCodeSheet(status: store.status)
        }
        .sheet(isPresented: $showDriveLinkSheet) {
            DriveLinkSheet(store: store)
        }
    }
}

struct RepoDetailView: View {
    @Bindable var store: RepoDropStore
    @Binding var showQrSheet: Bool
    @Binding var showDriveLinkSheet: Bool
    @State private var isDropTargeted = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                // Hero card
                GroupBox {
                    HStack(spacing: 16) {
                        Image(systemName: "globe")
                            .font(.system(size: 28))
                            .foregroundStyle(.tint)
                        VStack(alignment: .leading, spacing: 4) {
                            HStack(spacing: 8) {
                                Text(store.status?.label ?? "RepoDrop Local")
                                    .font(.title3.bold())
                                Text(store.isServerRunning ? "Đang chạy" : "Đã dừng")
                                    .font(.caption.bold())
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 2)
                                    .background(store.isServerRunning ? Color.green.opacity(0.2) : Color.secondary.opacity(0.2))
                                    .clipShape(Capsule())
                            }
                            Text(store.status?.lanUrl ?? "http://...")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Sao chép") { store.copyLanUrl() }
                        Button("Mã QR") { showQrSheet = true }
                        Button(store.isServerRunning ? "Tắt máy chủ" : "Bật máy chủ") {
                            store.toggleServer()
                        }
                        .buttonStyle(.borderedProminent)
                    }
                    .padding(6)
                }

                // Drag & drop zone
                GroupBox {
                    HStack(spacing: 14) {
                        Image(systemName: "arrow.down.doc.fill")
                            .font(.system(size: 26))
                            .foregroundStyle(.tint)
                        VStack(alignment: .leading, spacing: 2) {
                            Text("Kéo thả tệp .deb hoặc .ipa vào đây")
                                .font(.headline)
                            Text("Tự đóng gói .ipa thành gói Cydia/Sileo hoặc gắn link Google Drive cài nóng.")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("IPA từ Drive") { showDriveLinkSheet = true }
                        Button("Chọn tệp...") { pickFiles() }
                        Button("Mở thư mục") { store.openRepoFolder() }
                    }
                    .padding(10)
                }
                .overlay(
                    RoundedRectangle(cornerRadius: 8)
                        .stroke(isDropTargeted ? Color.accentColor : Color.clear, lineWidth: 2)
                )
                .onDrop(of: [.fileURL], isTargeted: $isDropTargeted) { providers in
                    handleDrop(providers)
                }

                // Package list
                HStack {
                    Text("Ứng dụng trong kho")
                        .font(.title3.bold())
                    Spacer()
                    Text("\(store.packages.filter(\.enabled).count)/\(store.packages.count) đang bật")
                        .foregroundStyle(.secondary)
                }

                if store.packages.isEmpty {
                    Text("Chưa có gói nào. Hãy kéo thả .deb/.ipa hoặc vào tab Đồng bộ để kéo từ GitHub / Google Drive.")
                        .foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .center)
                        .padding(24)
                } else {
                    ForEach(store.packages) { pkg in
                        GroupBox {
                            HStack {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(pkg.name.isEmpty ? pkg.package : pkg.name)
                                        .font(.headline)
                                    Text("v\(pkg.version) · \(pkg.architecture) · \(ByteCountFormatter.string(fromByteCount: pkg.size, countStyle: .file)) · \(pkg.sourceKind.uppercased())")
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                }
                                Spacer()
                                Toggle("", isOn: Binding(
                                    get: { pkg.enabled },
                                    set: { val in Task { await store.togglePackage(pkg, enabled: val) } }
                                ))
                                .labelsHidden()
                                Button(role: .destructive) {
                                    Task { await store.removePackage(pkg) }
                                } label: {
                                    Image(systemName: "trash")
                                }
                                .buttonStyle(.borderless)
                            }
                            .padding(4)
                        }
                    }
                }
            }
            .padding(20)
        }
    }

    private func pickFiles() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        panel.allowedContentTypes = [UTType(filenameExtension: "deb") ?? .data, UTType(filenameExtension: "ipa") ?? .data]
        if panel.runModal() == .OK {
            let urls = panel.urls
            Task { await store.importFiles(urls) }
        }
    }

    private func handleDrop(_ providers: [NSItemProvider]) -> Bool {
        var accepted = false
        for provider in providers {
            if provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
                accepted = true
                provider.loadItem(forTypeIdentifier: UTType.fileURL.identifier, options: nil) { item, _ in
                    guard let data = item as? Data,
                          let url = URL(dataRepresentation: data, relativeTo: nil) else { return }
                    Task { @MainActor in
                        await store.importFiles([url])
                    }
                }
            }
        }
        return accepted
    }
}

struct SyncDetailView: View {
    @Bindable var store: RepoDropStore
    @State private var showAddGitHub = false
    @State private var showAddDrive = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Đồng bộ tự động")
                            .font(.title2.bold())
                        Text("GitHub Releases / Actions Artifacts và Google Drive API")
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Bộ 4 repo hệ sinh thái") {
                        Task { await store.addEcosystemSources() }
                    }
                    Button("Thêm GitHub") { showAddGitHub = true }
                    Button("Thêm Google Drive") { showAddDrive = true }
                    Button("Đồng bộ tất cả") {
                        Task { await store.syncSources() }
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(store.isSyncing)
                }

                if store.isSyncing {
                    ProgressView("Đang quét & tải gói...")
                }

                ForEach(store.sources) { src in
                    GroupBox {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(src.name.isEmpty ? (src.repository ?? src.driveFolderId ?? src.id) : src.name)
                                    .font(.headline)
                                let target = src.kind == "github" ? (src.repository ?? "") : (src.driveFolderId ?? src.driveFileId ?? "")
                                Text("\(src.kind.uppercased()) · \(target) · prefer=\(src.preferKind) · \(src.lastSyncSummary ?? "Chưa đồng bộ")")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button("Đồng bộ") {
                                Task { await store.syncSources(selector: src.id) }
                            }
                            .disabled(store.isSyncing)
                            Button(role: .destructive) {
                                Task { await store.removeSource(src.id) }
                            } label: {
                                Image(systemName: "trash")
                            }
                            .buttonStyle(.borderless)
                        }
                        .padding(4)
                    }
                }

                if let res = store.lastSyncResult, !res.items.isEmpty {
                    Text("Kết quả gần nhất").font(.headline)
                    ForEach(res.items) { item in
                        Text("[\(item.action)] \(item.sourceName) · \(item.assetName) — \(item.message)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
            }
            .padding(20)
        }
        .sheet(isPresented: $showAddGitHub) { AddGitHubSheet(store: store) }
        .sheet(isPresented: $showAddDrive) { AddDriveApiSheet(store: store) }
    }
}

struct SettingsDetailView: View {
    @Bindable var store: RepoDropStore
    @State private var label: String = ""
    @State private var port: String = "8088"
    @State private var repoPath: String = ""

    var body: some View {
        Form {
            Section("Cấu hình kho Cydia & Sileo") {
                TextField("Tên hiển thị (Origin/Label)", text: $label)
                TextField("Cổng HTTP", text: $port)
                TextField("Thư mục kho (trống = mặc định)", text: $repoPath)
                Button("Lưu cấu hình") {
                    let p = Int(port) ?? 8088
                    Task { await store.saveSettings(label: label, port: p, repoPath: repoPath) }
                }
                .buttonStyle(.borderedProminent)
            }
            Section("Nhật ký máy chủ") {
                if store.serverLogs.isEmpty {
                    Text("Chưa có log.").foregroundStyle(.secondary)
                } else {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 2) {
                            ForEach(Array(store.serverLogs.enumerated()), id: \.offset) { _, line in
                                Text(line).font(.system(.caption, design: .monospaced))
                            }
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .frame(height: 180)
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
            label = store.status?.label ?? "RepoDrop Local"
            port = String(store.status?.port ?? 8088)
            repoPath = store.customRepoPath
        }
    }
}

struct QrCodeSheet: View {
    let status: RepoStatusSummary?
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 14) {
            Text("Quét QR bằng Camera / Sileo").font(.headline)
            if let lan = status?.lanUrl, let img = QrCodeGenerator.renderImage(from: lan) {
                Image(nsImage: img).interpolation(.none).resizable().frame(width: 220, height: 220)
                Text("Cydia: \(lan)").font(.caption).textSelection(.enabled)
            }
            if let sileo = status?.sileoUrl {
                Text("Sileo: \(sileo)").font(.caption2).foregroundStyle(.secondary).textSelection(.enabled)
            }
            Button("Đóng") { dismiss() }
                .buttonStyle(.borderedProminent)
        }
        .padding(24)
    }
}

struct DriveLinkSheet: View {
    @Bindable var store: RepoDropStore
    @Environment(\.dismiss) private var dismiss
    @State private var url = ""
    @State private var name = ""
    @State private var version = "1.0"

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Thêm IPA cài nóng từ Google Drive").font(.headline)
            TextField("URL Google Drive hoặc link .ipa", text: $url)
            TextField("Tên ứng dụng (tùy chọn)", text: $name)
            TextField("Phiên bản", text: $version)
            HStack {
                Spacer()
                Button("Hủy") { dismiss() }
                Button("Thêm") {
                    Task {
                        await store.addDriveLink(url: url, name: name, version: version)
                        dismiss()
                    }
                }
                .buttonStyle(.borderedProminent)
                .disabled(url.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}

struct AddGitHubSheet: View {
    @Bindable var store: RepoDropStore
    @Environment(\.dismiss) private var dismiss
    @State private var repo = ""
    @State private var name = ""
    @State private var token = ""
    @State private var prefer = "deb"
    @State private var pattern = ""
    @State private var actions = false
    @State private var prerelease = false

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Thêm nguồn GitHub").font(.headline)
            TextField("Repository (owner/repo)", text: $repo)
            TextField("Tên hiển thị (tùy chọn)", text: $name)
            SecureField("GitHub Token (tùy chọn)", text: $token)
            Picker("Ưu tiên", selection: $prefer) {
                Text("deb (tự đóng gói .ipa nếu thiếu)").tag("deb")
                Text("ipa").tag("ipa")
                Text("all").tag("all")
            }
            TextField("Lọc tên file (VD: *rootful*)", text: $pattern)
            Toggle("Quét GitHub Actions Artifacts", isOn: $actions)
            Toggle("Bao gồm Pre-release", isOn: $prerelease)
            HStack {
                Spacer()
                Button("Hủy") { dismiss() }
                Button("Lưu") {
                    Task {
                        await store.addGitHubSource(repo: repo, name: name, token: token, prefer: prefer, pattern: pattern, actions: actions, prerelease: prerelease)
                        dismiss()
                    }
                }
                .buttonStyle(.borderedProminent)
                .disabled(repo.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}

struct AddDriveApiSheet: View {
    @Bindable var store: RepoDropStore
    @Environment(\.dismiss) private var dismiss
    @State private var name = ""
    @State private var folderId = ""
    @State private var fileId = ""
    @State private var apiKey = ""
    @State private var oauthToken = ""
    @State private var pattern = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Thêm nguồn Google Drive API").font(.headline)
            TextField("Tên nguồn", text: $name)
            TextField("Folder ID", text: $folderId)
            TextField("Hoặc File ID", text: $fileId)
            SecureField("Google Drive API Key", text: $apiKey)
            SecureField("Hoặc OAuth Bearer Token", text: $oauthToken)
            TextField("Lọc tên file (tùy chọn)", text: $pattern)
            HStack {
                Spacer()
                Button("Hủy") { dismiss() }
                Button("Lưu") {
                    Task {
                        await store.addDriveSource(name: name, folderId: folderId, fileId: fileId, apiKey: apiKey, oauthToken: oauthToken, pattern: pattern)
                        dismiss()
                    }
                }
                .buttonStyle(.borderedProminent)
                .disabled((folderId.isEmpty && fileId.isEmpty) || (apiKey.isEmpty && oauthToken.isEmpty))
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}
