import Foundation

struct RepoStatusSummary: Codable, Sendable {
    let repoPath: String
    let origin: String
    let label: String
    let port: Int
    let lanIp: String
    let lanUrl: String
    let sileoUrl: String
    let packageCount: Int
    let enabledPackageCount: Int
    let syncSourceCount: Int
}

struct RepoPackageEntry: Codable, Identifiable, Sendable {
    var id: String { fileName }
    let fileName: String
    let package: String
    let name: String
    let version: String
    let architecture: String
    let size: Int64
    let enabled: Bool
    let sourceKind: String
    let remoteUrl: String?
}

struct SyncSourceConfig: Codable, Identifiable, Sendable {
    let id: String
    let kind: String
    let name: String
    let enabled: Bool
    let repository: String?
    let gitHubToken: String?
    let includeActionsArtifacts: Bool
    let includePrereleases: Bool
    let driveApiKey: String?
    let driveOAuthToken: String?
    let driveFolderId: String?
    let driveFileId: String?
    let preferKind: String
    let assetPattern: String?
    let lastSyncedUtc: String?
    let lastSyncTagOrEtag: String?
    let lastSyncSummary: String?
}

struct SyncItemOutcome: Codable, Identifiable, Sendable {
    var id: String { "\(sourceId)-\(assetName)-\(action)-\(message)" }
    let sourceId: String
    let sourceName: String
    let assetName: String
    let action: String
    let packageId: String
    let version: String
    let architecture: String
    let message: String
}

struct SyncRunResult: Codable, Sendable {
    let sourcesProcessed: Int
    let addedCount: Int
    let updatedCount: Int
    let skippedCount: Int
    let failedCount: Int
    let items: [SyncItemOutcome]
    let errors: [String]
}
