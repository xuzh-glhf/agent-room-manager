// make_icon.swift — draws the RoomManager app icon (1024x1024 PNG).
// Usage: make_icon <out.png>
import AppKit

let out = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "icon_1024.png"
let S: CGFloat = 1024
guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(S), pixelsHigh: Int(S),
                                 bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                 colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else {
    fatalError("no bitmap")
}
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

// Background rounded square with a blue -> violet gradient.
let bgRect = CGRect(x: 64, y: 64, width: S - 128, height: S - 128)
let bgPath = NSBezierPath(roundedRect: bgRect, xRadius: 220, yRadius: 220)
let grad = NSGradient(colors: [
    NSColor(srgbRed: 0.22, green: 0.44, blue: 0.96, alpha: 1),
    NSColor(srgbRed: 0.44, green: 0.24, blue: 0.86, alpha: 1),
])!
grad.draw(in: bgPath, angle: -90)

// Back bubble (translucent).
NSColor(white: 1, alpha: 0.28).setFill()
NSBezierPath(roundedRect: CGRect(x: 190, y: 470, width: 430, height: 290), xRadius: 88, yRadius: 88).fill()

// Front bubble (white) with a tail.
let bubble = NSBezierPath(roundedRect: CGRect(x: 350, y: 250, width: 480, height: 340), xRadius: 96, yRadius: 96)
NSColor.white.setFill()
bubble.fill()
let tail = NSBezierPath()
tail.move(to: CGPoint(x: 690, y: 268))
tail.line(to: CGPoint(x: 800, y: 268))
tail.line(to: CGPoint(x: 826, y: 160))
tail.close()
tail.fill()

// Three dots in the accent blue.
NSColor(srgbRed: 0.30, green: 0.36, blue: 0.88, alpha: 1).setFill()
for cx in [CGFloat(470), CGFloat(590), CGFloat(710)] {
    NSBezierPath(ovalIn: CGRect(x: cx - 32, y: 388, width: 64, height: 64)).fill()
}

NSGraphicsContext.restoreGraphicsState()
guard let png = rep.representation(using: .png, properties: [:]) else { fatalError("no png") }
try png.write(to: URL(fileURLWithPath: out))
print("wrote \(out)")
