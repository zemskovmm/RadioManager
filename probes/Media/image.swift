import AppKit
let image = NSImage(size: NSSize(width: 800, height: 100))
image.lockFocus()
NSColor.white.setFill()
NSRect(x: 0, y: 0, width: 800, height: 100).fill()
let text = "The bridge may open Tuesday." as NSString
text.draw(at: NSPoint(x: 24, y: 30), withAttributes: [.font: NSFont.systemFont(ofSize: 38), .foregroundColor: NSColor.black])
image.unlockFocus()
let bitmap = NSBitmapImageRep(data: image.tiffRepresentation!)!
try bitmap.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: ProcessInfo.processInfo.environment["RM_MEDIA_IMAGE"]!))
