// snapshot.swift — renders the app's SwiftUI views offscreen to PNG (UI verification without screen-recording permission).
// Build with: -D ROOM_MANAGER_SNAPSHOT (disables the @main App struct) together with RoomCore.swift + RoomManagerApp.swift.
// Usage: snapshot <main|sheet|new-sheet|empty> <out.png>
import SwiftUI
import AppKit

let args = CommandLine.arguments
let mode = args.count > 1 ? args[1] : "main"
let outPath = args.count > 2 ? args[2] : "/tmp/snapshot.png"

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
app.appearance = NSAppearance(named: .aqua)

func pump(_ seconds: TimeInterval) {
    RunLoop.main.run(until: Date().addingTimeInterval(seconds))
}

func render<V: View>(_ view: V, width: CGFloat, height: CGFloat, to path: String) {
    let host = NSHostingView(rootView: view)
    host.frame = NSRect(x: 0, y: 0, width: width, height: height)
    let window = NSWindow(contentRect: host.frame, styleMask: [.titled], backing: .buffered, defer: false)
    window.contentView = host
    window.isReleasedWhenClosed = false
    host.layoutSubtreeIfNeeded()
    pump(0.4)
    host.layoutSubtreeIfNeeded()
    host.displayIfNeeded()
    guard let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) else {
        print("no bitmap rep"); exit(2)
    }
    host.cacheDisplay(in: host.bounds, to: rep)
    guard let png = rep.representation(using: .png, properties: [:]) else {
        print("no png"); exit(3)
    }
    do {
        try png.write(to: URL(fileURLWithPath: path))
        print("wrote \(path) \(Int(rep.pixelsWide))x\(Int(rep.pixelsHigh))")
    } catch {
        print("write failed: \(error)")
        exit(4)
    }
}

if mode == "sheet" || mode == "new-sheet" {
    let store = RoomStore()
    store.refresh()
    let deadline = Date().addingTimeInterval(5)
    while store.rooms.count < 2 && Date() < deadline { pump(0.05) }
    let sheet = NewRoomSheet(store: store)
    let host = NSHostingView(rootView: sheet)
    let size = host.fittingSize
    print("sheet fitting size: \(size)")
    render(sheet.frame(width: max(size.width, 620), height: size.height), width: max(size.width, 620), height: size.height, to: outPath)
} else {
    let store = RoomStore()
    store.refresh()
    // Wait until the first refresh has produced results (rooms list is populated after probing).
    let deadline = Date().addingTimeInterval(6)
    pump(0.1)
    while store.rooms.isEmpty && Date() < deadline { pump(0.05) }
    // Give a moment for a second refresh in case probing was mid-flight.
    pump(0.5)
    let view = ContentView().environmentObject(store).frame(width: 880, height: 580)
    render(view, width: 880, height: 580, to: outPath)
    print("rooms: " + store.rooms.map { "\($0.name):\($0.running ? "running" : "stopped")@\($0.configuredPort)" }.joined(separator: ", "))
}
