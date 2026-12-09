// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "RepoDropMac",
    platforms: [
        .macOS(.v14)
    ],
    products: [
        .executable(name: "RepoDropMac", targets: ["RepoDropMac"])
    ],
    targets: [
        .executableTarget(
            name: "RepoDropMac",
            path: "Sources/RepoDropMac"
        )
    ]
)
