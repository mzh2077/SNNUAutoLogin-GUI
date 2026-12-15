// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "SNNUAutoLoginMac",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "SNNUAutoLoginKit", targets: ["SNNUAutoLoginKit"]),
        .executable(name: "SNNUAutoLoginMac", targets: ["SNNUAutoLoginMac"])
    ],
    targets: [
        .target(name: "SNNUAutoLoginKit", path: "Sources/SNNUAutoLoginKit"),
        .executableTarget(
            name: "SNNUAutoLoginMac",
            dependencies: ["SNNUAutoLoginKit"],
            path: "Sources/SNNUAutoLoginMac"
        ),
        .testTarget(
            name: "SNNUAutoLoginKitTests",
            dependencies: ["SNNUAutoLoginKit"],
            path: "Tests/SNNUAutoLoginKitTests"
        )
    ]
)
