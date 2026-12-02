// Draws a picture on the white rounded tile of a macOS app icon, in every size iconutil needs.
//   xcrun swift make-icon.swift <picture.png> <AppIcon.iconset>
import CoreGraphics
import Foundation
import ImageIO

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}

let arguments = CommandLine.arguments
if arguments.count != 3 { fail("usage: make-icon.swift <picture.png> <AppIcon.iconset>") }
guard let source = CGImageSourceCreateWithURL(URL(fileURLWithPath: arguments[1]) as CFURL, nil),
      let picture = CGImageSourceCreateImageAtIndex(source, 0, nil)
else { fail("cannot read \(arguments[1])") }
let iconset = URL(fileURLWithPath: arguments[2], isDirectory: true)

func draw(_ pixels: Int, to name: String) {
    guard let context = CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0,
                                  space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
    else { fail("cannot draw \(name)") }
    context.interpolationQuality = .high
    // Apple's icon grid: on a 1024 canvas the tile is 824 wide with a corner radius of 185.
    let unit = CGFloat(pixels) / 1024
    let tile = CGRect(x: 100 * unit, y: 100 * unit, width: 824 * unit, height: 824 * unit)
    context.addPath(CGPath(roundedRect: tile, cornerWidth: 185 * unit, cornerHeight: 185 * unit, transform: nil))
    context.clip()
    context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
    context.fill(tile)
    // The whole picture, centred and not stretched.
    let scale = min(tile.width / CGFloat(picture.width), tile.height / CGFloat(picture.height))
    let size = CGSize(width: CGFloat(picture.width) * scale, height: CGFloat(picture.height) * scale)
    context.draw(picture, in: CGRect(x: tile.midX - size.width / 2, y: tile.midY - size.height / 2, width: size.width, height: size.height))

    let file = iconset.appendingPathComponent(name)
    guard let image = context.makeImage(),
          let destination = CGImageDestinationCreateWithURL(file as CFURL, "public.png" as CFString, 1, nil)
    else { fail("cannot write \(name)") }
    CGImageDestinationAddImage(destination, image, nil)
    if !CGImageDestinationFinalize(destination) { fail("cannot write \(name)") }
}

do { try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true) }
catch { fail("cannot create \(iconset.path): \(error)") }
for points in [16, 32, 128, 256, 512] {
    draw(points, to: "icon_\(points)x\(points).png")
    draw(points * 2, to: "icon_\(points)x\(points)@2x.png")
}
