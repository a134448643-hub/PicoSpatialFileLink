// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "PicoSpatialFileLinkMac",
    platforms: [
        .macOS(.v12)
    ],
    products: [
        .executable(
            name: "PicoSpatialFileLinkMac",
            targets: ["PicoSpatialFileLinkMac"]
        )
    ],
    targets: [
        .executableTarget(
            name: "PicoSpatialFileLinkMac",
            path: "Sources/PicoSpatialFileLinkMac",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("CoreGraphics"),
                .linkedFramework("CryptoKit"),
                .linkedFramework("ImageIO"),
                .linkedFramework("QuickLookThumbnailing"),
                .linkedFramework("ApplicationServices"),
                .linkedFramework("UniformTypeIdentifiers")
            ]
        )
    ]
)
