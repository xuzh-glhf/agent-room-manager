// CLI test harness for RoomCore.swift.
// Run with ROOM_MANAGER_ROOMS_ROOT / ROOM_MANAGER_DEFAULT_HOME / ROOM_MANAGER_CLI pointing to temp dirs.
import Foundation
import Darwin

var failures = 0
var passed = 0
func check(_ cond: Bool, _ msg: String) {
    if cond { passed += 1; print("  ok   \(msg)") } else { failures += 1; print("  FAIL \(msg)") }
}
func section(_ s: String) { print("\n== \(s)") }

let fm = FileManager.default
let env = ProcessInfo.processInfo.environment
let roomsRoot = RoomOps.normalized(RoomPaths.roomsRoot)
let mainHome = RoomOps.normalized(RoomPaths.defaultHome)
check(roomsRoot.hasPrefix("/tmp/"), "test rooms root is under /tmp (\(roomsRoot))")
check(mainHome.hasPrefix("/tmp/"), "test default home is under /tmp (\(mainHome))")
check(fm.isExecutableFile(atPath: RoomPaths.cli), "CLI exists: \(RoomPaths.cli)")

// Ensure the fake "main" room dir exists (protection target).
try fm.createDirectory(atPath: mainHome + "/agents", withIntermediateDirectories: true)
try "x".write(toFile: mainHome + "/room.db", atomically: true, encoding: .utf8)

section("validateName")
check(RoomOps.validateName("project-b") == nil, "project-b ok")
check(RoomOps.validateName("a.b_c-1") == nil, "a.b_c-1 ok")
check(RoomOps.validateName("A") == nil, "single char ok")
check(RoomOps.validateName(String(repeating: "a", count: 40)) == nil, "40 chars ok")
check(RoomOps.validateName(String(repeating: "a", count: 41)) != nil, "41 chars rejected")
check(RoomOps.validateName("") != nil, "empty rejected")
check(RoomOps.validateName("   ") != nil, "blank rejected")
check(RoomOps.validateName("bad name") != nil, "space rejected")
check(RoomOps.validateName("bad/name") != nil, "slash rejected")
check(RoomOps.validateName("..") != nil, ".. rejected")
check(RoomOps.validateName(".hidden") != nil, "leading dot rejected")
check(RoomOps.validateName("-x") != nil, "leading dash rejected")
check(RoomOps.validateName("中文") != nil, "non-ascii rejected")
check(RoomOps.validateName("é") != nil, "accented rejected")

section("validateRoomHome / validateCustomHome")
check(RoomOps.validateRoomHome(RoomPaths.defaultHome) != nil, "default home rejected")
check(RoomOps.validateRoomHome((mainHome as NSString).deletingLastPathComponent) != nil, "ancestor of main home rejected")
check(RoomOps.validateRoomHome(mainHome + "/sub") != nil, "inside main home rejected")
check(RoomOps.validateRoomHome(roomsRoot) != nil, "rooms root itself rejected")
check(RoomOps.validateRoomHome("/") != nil, "/ rejected")
check(RoomOps.validateRoomHome(NSHomeDirectory()) != nil, "user home rejected")
check(RoomOps.validateRoomHome(roomsRoot + "/okname") == nil, "roomsRoot/okname ok")
check(RoomOps.validateCustomHome(mainHome) != nil, "custom: non-empty main home rejected")
check(RoomOps.validateCustomHome(roomsRoot + "/nonexistent-custom") == nil, "custom: nonexistent ok")
check(RoomOps.validateRoomHome("/etc") == nil, "sanity: /etc not special-cased (user dirs only)")

section("ports")
let freePort = RoomOps.suggestedPort(reserved: [])
check(freePort >= 8750, "suggested port >= 8750 (\(freePort))")
check(RoomOps.isTCPPortFree(freePort), "suggested port is free")
// Occupy a port with a listener and confirm it is detected as busy / skipped.
let busyPort = freePort
let listenFD = socket(AF_INET, SOCK_STREAM, 0)
var yes: Int32 = 1
setsockopt(listenFD, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
var laddr = sockaddr_in()
laddr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
laddr.sin_family = sa_family_t(AF_INET)
laddr.sin_port = in_port_t(UInt16(busyPort).bigEndian)
laddr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))
let bound = withUnsafePointer(to: &laddr) { p in
    p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in bind(listenFD, sa, socklen_t(MemoryLayout<sockaddr_in>.size)) }
}
check(bound == 0 && listen(listenFD, 4) == 0, "test listener bound on \(busyPort)")
check(!RoomOps.isTCPPortFree(busyPort), "bound port reported busy")
let nextFree = RoomOps.suggestedPort(reserved: [])
check(nextFree != busyPort && nextFree > busyPort, "suggested port skips busy port (\(busyPort) -> \(nextFree))")
close(listenFD)

section("probe on nonexistent / empty dirs")
let t0 = Date()
let rtNone = RoomOps.probe(home: "/tmp/rmtest-definitely-missing")
check(!rtNone.running, "missing dir -> not running")
check(Date().timeIntervalSince(t0) < 1.0, "probe of missing dir is fast")
let rtMain = RoomOps.probe(home: mainHome)
check(!rtMain.running, "fake main room -> not running")

section("create + autostart alpha")
let portAlpha = nextFree
let homeAlpha = roomsRoot + "/alpha"
let alphaStart = Date()
let msgAlpha = try RoomOps.createRoom(name: "alpha", home: homeAlpha, port: portAlpha, chatSrc: nil, autoStart: true, customDir: false)
print("    -> \(msgAlpha)")
check(msgAlpha.contains("已创建并启动"), "create message says created+started")
var rtAlpha = RoomOps.probe(home: homeAlpha)
check(rtAlpha.running, "alpha running after autostart")
check(rtAlpha.webPort == portAlpha, "alpha web port == requested (\(String(describing: rtAlpha.webPort)))")
check((rtAlpha.pid ?? 0) > 0, "alpha has pid")
check(rtAlpha.messages == 0, "alpha messages == 0 (\(String(describing: rtAlpha.messages)))")
check(rtAlpha.version != nil, "alpha version present")
let dirAttrs = try fm.attributesOfItem(atPath: homeAlpha)
let perms = (dirAttrs[.posixPermissions] as? NSNumber)?.intValue ?? 0
check(perms & 0o777 == 0o700, "alpha dir mode 0700 (got \(String(perms & 0o777, radix: 8)))")
let metaAlpha = RoomOps.readMeta(home: homeAlpha)
check(metaAlpha?.name == "alpha" && metaAlpha?.port == portAlpha && metaAlpha?.chat_src == nil, "alpha meta written")
check(fm.fileExists(atPath: homeAlpha + "/room.db"), "alpha room.db exists")
check(RoomOps.readPortFile(home: homeAlpha) == portAlpha, "alpha roomd.port == \(portAlpha)")
check(Date().timeIntervalSince(alphaStart) < 12, "autostart took \(String(format: "%.2f", Date().timeIntervalSince(alphaStart)))s")
let pingAlpha = RoomSocket.ping(home: homeAlpha)
check(pingAlpha?["home"] as? String == homeAlpha, "ping home matches")

section("room docs: README.md + ./room launcher")
let readmeAlphaPath = homeAlpha + "/README.md"
let readmeAlpha = (try? String(contentsOfFile: readmeAlphaPath, encoding: .utf8)) ?? ""
check(fm.fileExists(atPath: readmeAlphaPath), "alpha README.md written")
check(readmeAlpha.hasPrefix("# alpha · Agent Room 使用说明"), "README title has room name")
check(readmeAlpha.contains(homeAlpha), "README contains room dir")
check(readmeAlpha.contains("http://127.0.0.1:\(portAlpha)/"), "README contains board URL")
check(readmeAlpha.contains("\"ROOM_PORT\": \"\(portAlpha)\""), "README contains MCP env with port")
check(readmeAlpha.contains(RoomOps.normalized(RoomPaths.cli)), "README contains CLI path")
let launcherAlpha = homeAlpha + "/room"
check(fm.isExecutableFile(atPath: launcherAlpha), "alpha ./room launcher is executable")
let launcherSrc = (try? String(contentsOfFile: launcherAlpha, encoding: .utf8)) ?? ""
check(launcherSrc.contains("ROOM_HOME=\"$HERE\"") && launcherSrc.contains("ROOM_PORT=\"${ROOM_PORT:-\(portAlpha)}\""), "launcher pins ROOM_HOME and ROOM_PORT")
let lp = Process()
lp.executableURL = URL(fileURLWithPath: launcherAlpha)
lp.arguments = ["status", "--json"]
let lpOut = Pipe()
lp.standardOutput = lpOut
lp.standardError = Pipe()
do { try lp.run(); lp.waitUntilExit() } catch { check(false, "launcher run failed: \(error)") }
let lpText = String(data: lpOut.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
check(lp.terminationStatus == 0 && lpText.contains("\"ping\"") && lpText.contains(homeAlpha), "./room status --json works via launcher")
// writeRoomDocs never overwrites an existing README.md / launcher (also used for backfill of older rooms)
try? "# custom readme\n".write(toFile: readmeAlphaPath, atomically: true, encoding: .utf8)
let rewritten = (try? RoomOps.writeRoomDocs(name: "alpha", home: homeAlpha, port: portAlpha)) ?? []
check(rewritten.isEmpty, "writeRoomDocs is a no-op when files exist")
check((try? String(contentsOfFile: readmeAlphaPath, encoding: .utf8)) == "# custom readme\n", "existing README.md is preserved")

section("start is idempotent")
let pidBefore = rtAlpha.pid ?? 0
_ = try RoomOps.start(home: homeAlpha, port: portAlpha, chatSrc: nil)
rtAlpha = RoomOps.probe(home: homeAlpha)
check(rtAlpha.running && rtAlpha.pid == pidBefore, "second start keeps same pid (\(String(describing: rtAlpha.pid)))")
check(rtAlpha.webPort == portAlpha, "port unchanged after restart")

section("duplicate create rejected")
var dupRejected = false
do { _ = try RoomOps.createRoom(name: "alpha", home: homeAlpha, port: portAlpha, chatSrc: nil, autoStart: false, customDir: false) } catch { dupRejected = true }
check(dupRejected, "creating alpha again is rejected")
var badNameRejected = false
do { _ = try RoomOps.createRoom(name: "bad name", home: roomsRoot + "/bad name", port: 8901, chatSrc: nil, autoStart: false, customDir: false) } catch { badNameRejected = true }
check(badNameRejected, "bad name rejected by createRoom")
var badPortRejected = false
do { _ = try RoomOps.createRoom(name: "portx", home: roomsRoot + "/portx", port: 80, chatSrc: nil, autoStart: false, customDir: false) } catch { badPortRejected = true }
check(badPortRejected, "port 80 rejected")
check(!fm.fileExists(atPath: roomsRoot + "/portx"), "rejected create left no dir")
var badChatRejected = false
do { _ = try RoomOps.createRoom(name: "chatx", home: roomsRoot + "/chatx", port: 8902, chatSrc: "/tmp/rmtest-no-such-chat.md", autoStart: false, customDir: false) } catch { badChatRejected = true }
check(badChatRejected, "missing chat source rejected")
check(!fm.fileExists(atPath: roomsRoot + "/chatx"), "rejected chat create left no dir")

section("port collision rolls forward (beta same ROOM_PORT)")
let homeBeta = roomsRoot + "/beta"
let msgBeta = try RoomOps.createRoom(name: "beta", home: homeBeta, port: portAlpha, chatSrc: nil, autoStart: true, customDir: false)
print("    -> \(msgBeta)")
let rtBeta = RoomOps.probe(home: homeBeta)
check(rtBeta.running, "beta running")
check(rtBeta.webPort != nil && rtBeta.webPort! != portAlpha, "beta shifted off the busy port (\(String(describing: rtBeta.webPort)))")
check((rtBeta.webPort ?? 0) > portAlpha && (rtBeta.webPort ?? 0) <= portAlpha + 30, "beta port within +30")
check(RoomOps.readPortFile(home: homeBeta) == rtBeta.webPort, "beta roomd.port holds the shifted port")
check(RoomOps.readMeta(home: homeBeta)?.port == portAlpha, "beta meta keeps configured port")
check(RoomOps.probe(home: homeAlpha).webPort == portAlpha, "alpha unaffected on its port")
let readmeBeta = (try? String(contentsOfFile: homeBeta + "/README.md", encoding: .utf8)) ?? ""
check(readmeBeta.hasPrefix("# beta · Agent Room 使用说明"), "beta README written with its own name")
check(readmeBeta.contains("看板端口：\(portAlpha)，"), "beta README uses configured port")

section("stop beta")
try RoomOps.stop(home: homeBeta, port: portAlpha, chatSrc: nil)
check(!RoomOps.probe(home: homeBeta).running, "beta stopped")
check(!fm.fileExists(atPath: homeBeta + "/room.sock"), "beta socket removed")
check(RoomOps.readPortFile(home: homeBeta) == rtBeta.webPort, "beta roomd.port persists after stop")
check(RoomOps.probe(home: homeAlpha).running, "alpha still running after stopping beta")
// stopping a stopped room is a no-op, not an error
var stopAgainThrew = false
do { try RoomOps.stop(home: homeBeta, port: portAlpha, chatSrc: nil) } catch { stopAgainThrew = true }
check(!stopAgainThrew, "stopping an already stopped room does not throw")

section("delete stopped room beta")
let trashPathBeta = try RoomOps.deleteRoom(home: homeBeta, port: portAlpha, chatSrc: nil)
print("    -> trashed at: \(trashPathBeta)")
check(!fm.fileExists(atPath: homeBeta), "beta dir gone")
check(!trashPathBeta.isEmpty && fm.fileExists(atPath: trashPathBeta), "beta exists in Trash")
if trashPathBeta.hasPrefix(NSHomeDirectory() + "/.Trash/") { try? fm.removeItem(atPath: trashPathBeta) }

section("delete running room alpha stops it first")
let trashPathAlpha = try RoomOps.deleteRoom(home: homeAlpha, port: portAlpha, chatSrc: nil)
print("    -> trashed at: \(trashPathAlpha)")
check(!fm.fileExists(atPath: homeAlpha), "alpha dir gone")
check(!RoomOps.isRunning(home: homeAlpha), "alpha daemon not running")
check(!trashPathAlpha.isEmpty && fm.fileExists(atPath: trashPathAlpha), "alpha exists in Trash")
if trashPathAlpha.hasPrefix(NSHomeDirectory() + "/.Trash/") { try? fm.removeItem(atPath: trashPathAlpha) }
check(RoomOps.isTCPPortFree(portAlpha), "port \(portAlpha) free again")

section("main room protection")
var mainDeleteRejected = false
do { _ = try RoomOps.deleteRoom(home: mainHome, port: 8749, chatSrc: nil) } catch { mainDeleteRejected = true; print("    -> \(error.localizedDescription)") }
check(mainDeleteRejected, "deleting default home rejected")
check(fm.fileExists(atPath: mainHome + "/room.db"), "main home untouched")
var ancestorDeleteRejected = false
do { _ = try RoomOps.deleteRoom(home: (mainHome as NSString).deletingLastPathComponent, port: 8749, chatSrc: nil) } catch { ancestorDeleteRejected = true }
check(ancestorDeleteRejected, "deleting parent of main home rejected")

section("custom dir + chat source, no autostart")
let chatFile = "/tmp/rmtest-chat.md"
try "hello chat\n".write(toFile: chatFile, atomically: true, encoding: .utf8)
let portGamma = RoomOps.suggestedPort(reserved: [])
let customHome = "/tmp/rmtest-custom/gamma"
let msgGamma = try RoomOps.createRoom(name: "gamma", home: customHome, port: portGamma, chatSrc: chatFile, autoStart: false, customDir: true)
print("    -> \(msgGamma)")
check(fm.fileExists(atPath: customHome + "/room-manager.json"), "custom room meta exists")
check((try? String(contentsOfFile: customHome + "/README.md", encoding: .utf8))?.hasPrefix("# gamma · Agent Room 使用说明") == true, "custom room README written")
check(fm.isExecutableFile(atPath: customHome + "/room"), "custom room ./room launcher written")
check(RoomOps.readMeta(home: customHome)?.chat_src == chatFile, "chat_src stored")
check(RoomOps.readRegistry().contains { $0.path == customHome && $0.name == "gamma" }, "custom room registered")
check(!RoomOps.probe(home: customHome).running, "gamma not started yet")
let msgGammaPath = customHome
let metaGamma = RoomOps.readMeta(home: msgGammaPath)
let rtGamma = try RoomOps.start(home: customHome, port: metaGamma?.port, chatSrc: metaGamma?.chat_src)
check(rtGamma.running, "gamma started via start()")
check(rtGamma.webPort == metaGamma?.port, "gamma on configured port")
// creating at the same custom non-empty dir is rejected
var customRejected = false
do { _ = try RoomOps.createRoom(name: "gamma2", home: customHome, port: nextFree + 1, chatSrc: nil, autoStart: false, customDir: true) } catch { customRejected = true }
check(customRejected, "existing non-empty custom dir rejected")
let trashGamma = try RoomOps.deleteRoom(home: customHome, port: metaGamma?.port, chatSrc: metaGamma?.chat_src)
check(!fm.fileExists(atPath: customHome), "gamma dir gone")
check(!RoomOps.readRegistry().contains { $0.path == customHome }, "custom room unregistered after delete")
if trashGamma.hasPrefix(NSHomeDirectory() + "/.Trash/") { try? fm.removeItem(atPath: trashGamma) }

section("cli error surfaces")
let badCli = RoomOps.runCLI(home: roomsRoot, port: nil, chatSrc: nil, args: ["daemon", "stop"], timeout: 10)
check(badCli.code == 0, "daemon stop on empty room exits 0 (code \(badCli.code): \(badCli.out))")

print("\npassed=\(passed) failed=\(failures)")
exit(failures == 0 ? 0 : 1)
