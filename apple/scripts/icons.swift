import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

enum IconError: Error { case source, context, output }

guard CommandLine.arguments.count == 3,
      let input = CGImageSourceCreateWithURL(URL(fileURLWithPath: CommandLine.arguments[1]) as CFURL, nil),
      let image = CGImageSourceCreateImageAtIndex(input, 0, nil) else { throw IconError.source }
let output = URL(fileURLWithPath: CommandLine.arguments[2], isDirectory: true)
let fm = FileManager.default
let info = ["author": "xcode", "version": 1] as [String: Any]

func writePNG(_ file: URL, size: Int, opaque: Bool) throws {
    let bitmap = opaque ? CGImageAlphaInfo.noneSkipLast : CGImageAlphaInfo.premultipliedLast
    let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!
    guard let context = CGContext(data: nil, width: size, height: size, bitsPerComponent: 8,
                                  bytesPerRow: 0, space: colorSpace, bitmapInfo: bitmap.rawValue) else { throw IconError.context }
    let rectangle = CGRect(x: 0, y: 0, width: size, height: size)
    if opaque {
        context.setFillColor(red: 0.06, green: 0.22, blue: 0.24, alpha: 1)
        context.fill(rectangle)
    }
    context.interpolationQuality = .high
    context.draw(image, in: rectangle)
    guard let rendered = context.makeImage(),
          let destination = CGImageDestinationCreateWithURL(file as CFURL, UTType.png.identifier as CFString, 1, nil) else {
        throw IconError.output
    }
    CGImageDestinationAddImage(destination, rendered, nil)
    guard CGImageDestinationFinalize(destination) else { throw IconError.output }
}

func catalog(_ name: String, images: [[String: String]], opaque: Bool) throws {
    let root = output.appendingPathComponent(name + ".xcassets", isDirectory: true)
    let directory = root.appendingPathComponent("AppIcon.appiconset", isDirectory: true)
    try fm.createDirectory(at: directory, withIntermediateDirectories: true)
    for record in images {
        let size = Int(record["size"]!.split(separator: "x")[0])!
        let scale = record["scale"] == "2x" ? 2 : 1
        try writePNG(directory.appendingPathComponent(record["filename"]!), size: size * scale, opaque: opaque)
    }
    try JSONSerialization.data(withJSONObject: ["info": info], options: [.prettyPrinted, .sortedKeys])
        .write(to: root.appendingPathComponent("Contents.json"))
    try JSONSerialization.data(withJSONObject: ["info": info, "images": images], options: [.prettyPrinted, .sortedKeys])
        .write(to: directory.appendingPathComponent("Contents.json"))
}

let macIcons = [16, 32, 128, 256, 512].flatMap { size in
    ["1x", "2x"].map { scale in
        ["idiom": "mac", "size": "\(size)x\(size)", "scale": scale, "filename": "biu-\(size)-\(scale).png"]
    }
}
try catalog("MacAssets", images: macIcons, opaque: false)
try catalog("IOSAssets", images: [["idiom": "universal", "platform": "ios", "size": "1024x1024", "filename": "biu-1024.png"]], opaque: true)
