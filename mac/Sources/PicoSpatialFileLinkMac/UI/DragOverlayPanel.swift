import Foundation
import AppKit

public final class NullOverlayPresenter: OverlayPresenting {
    public init() {}
    public func showDragOverlay(title: String, subtitle: String, tone: String, count: Int, thumbBase64: String?, autoHideMs: Int) {}
    public func updateDragThumb(title: String, subtitle: String, count: Int, thumbBase64: String) {}
    public func hideOverlay() {}
}

public final class DragOverlayPanel: OverlayPresenting {
    private final class OverlayContentView: NSView {
        var titleText: String = ""
        var subtitleText: String = ""
        var countValue: Int = 0
        var accentColor: NSColor = NSColor(srgbRed: 0.15, green: 0.73, blue: 1.0, alpha: 1.0)
        var thumbImage: NSImage?

        override func draw(_ dirtyRect: NSRect) {
            super.draw(dirtyRect)
            let bounds = self.bounds
            let bgPath = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.5, dy: 0.5), xRadius: 18, yRadius: 18)

            let gradient = NSGradient(
                starting: NSColor(srgbRed: 0.10, green: 0.13, blue: 0.18, alpha: 0.96),
                ending: NSColor(srgbRed: 0.06, green: 0.08, blue: 0.12, alpha: 0.96)
            )
            gradient?.draw(in: bgPath, angle: -90)

            accentColor.withAlphaComponent(0.85).setStroke()
            bgPath.lineWidth = 1.6
            bgPath.stroke()

            // Thumbnail box (AppKit bottom-left origin)
            let thumbRect = NSRect(x: 14, y: 15, width: 48, height: 48)
            let thumbPath = NSBezierPath(roundedRect: thumbRect, xRadius: 11, yRadius: 11)
            NSColor(srgbRed: 0.05, green: 0.06, blue: 0.09, alpha: 1.0).setFill()
            thumbPath.fill()

            NSGraphicsContext.saveGraphicsState()
            thumbPath.addClip()
            if let img = thumbImage {
                let iw = img.size.width
                let ih = img.size.height
                if iw > 0 && ih > 0 {
                    let scale = max(thumbRect.width / iw, thumbRect.height / ih)
                    let dw = iw * scale
                    let dh = ih * scale
                    let drawRect = NSRect(
                        x: thumbRect.midX - dw / 2,
                        y: thumbRect.midY - dh / 2,
                        width: dw,
                        height: dh
                    )
                    img.draw(in: drawRect, from: .zero, operation: .sourceOver, fraction: 1.0)
                }
            } else {
                let docRect = NSRect(x: thumbRect.minX + 14, y: thumbRect.minY + 11, width: 20, height: 26)
                accentColor.withAlphaComponent(0.9).setStroke()
                let docPath = NSBezierPath(roundedRect: docRect, xRadius: 3, yRadius: 3)
                docPath.lineWidth = 1.8
                docPath.stroke()
            }
            NSGraphicsContext.restoreGraphicsState()

            NSColor.white.withAlphaComponent(0.22).setStroke()
            thumbPath.lineWidth = 1.0
            thumbPath.stroke()

            if countValue > 1 {
                let badgeRect = NSRect(x: 47, y: 52, width: 24, height: 18)
                let badgePath = NSBezierPath(roundedRect: badgeRect, xRadius: 9, yRadius: 9)
                accentColor.setFill()
                badgePath.fill()

                let badgeAttrs: [NSAttributedString.Key: Any] = [
                    .font: NSFont.systemFont(ofSize: 10.5, weight: .bold),
                    .foregroundColor: NSColor(srgbRed: 0.04, green: 0.07, blue: 0.11, alpha: 1.0)
                ]
                let badgeStr = NSAttributedString(string: "\(countValue)", attributes: badgeAttrs)
                let bsz = badgeStr.size()
                badgeStr.draw(at: NSPoint(x: badgeRect.midX - bsz.width / 2, y: badgeRect.midY - bsz.height / 2))
            }

            let textLeft: CGFloat = 76
            let textW = bounds.width - textLeft - 14
            let para = NSMutableParagraphStyle()
            para.lineBreakMode = .byTruncatingTail

            let titleAttrs: [NSAttributedString.Key: Any] = [
                .font: NSFont.systemFont(ofSize: 13.5, weight: .semibold),
                .foregroundColor: NSColor(srgbRed: 0.97, green: 0.98, blue: 1.0, alpha: 1.0),
                .paragraphStyle: para
            ]
            let subAttrs: [NSAttributedString.Key: Any] = [
                .font: NSFont.systemFont(ofSize: 11.5, weight: .regular),
                .foregroundColor: accentColor,
                .paragraphStyle: para
            ]
            (titleText as NSString).draw(in: NSRect(x: textLeft, y: 40, width: textW, height: 22), withAttributes: titleAttrs)
            (subtitleText as NSString).draw(in: NSRect(x: textLeft, y: 17, width: textW, height: 20), withAttributes: subAttrs)
        }
    }

    private let panel: NSPanel
    private let contentView: OverlayContentView
    private var hideWorkItem: DispatchWorkItem?
    private var lastThumbBase64: String = ""

    public init() {
        let rect = NSRect(x: 0, y: 0, width: 428, height: 78)
        let p = NSPanel(
            contentRect: rect,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.level = .floating
        p.ignoresMouseEvents = true
        p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]

        let view = OverlayContentView(frame: rect)
        view.wantsLayer = true
        p.contentView = view

        self.panel = p
        self.contentView = view
    }

    public func showDragOverlay(title: String, subtitle: String, tone: String, count: Int, thumbBase64: String?, autoHideMs: Int) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.hideWorkItem?.cancel()
            self.hideWorkItem = nil
            self.applyContent(title: title, subtitle: subtitle, tone: tone, count: count, thumbBase64: thumbBase64)
            self.positionBottomCenterOnMouseScreen()
            self.panel.orderFrontRegardless()
            if autoHideMs > 0 {
                let item = DispatchWorkItem { [weak self] in
                    self?.panel.orderOut(nil)
                }
                self.hideWorkItem = item
                DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(autoHideMs), execute: item)
            }
        }
    }

    public func updateDragThumb(title: String, subtitle: String, count: Int, thumbBase64: String) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, self.panel.isVisible else { return }
            self.applyContent(title: title, subtitle: subtitle, tone: "info", count: count, thumbBase64: thumbBase64)
        }
    }

    public func hideOverlay() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.hideWorkItem?.cancel()
            self.hideWorkItem = nil
            self.panel.orderOut(nil)
        }
    }

    private func applyContent(title: String, subtitle: String, tone: String, count: Int, thumbBase64: String?) {
        contentView.titleText = title
        contentView.subtitleText = subtitle
        contentView.countValue = count
        if tone == "success" {
            contentView.accentColor = NSColor(srgbRed: 0.20, green: 0.83, blue: 0.60, alpha: 1.0)
        } else if tone == "error" {
            contentView.accentColor = NSColor(srgbRed: 0.97, green: 0.44, blue: 0.44, alpha: 1.0)
        } else {
            contentView.accentColor = NSColor(srgbRed: 0.15, green: 0.73, blue: 1.0, alpha: 1.0)
        }

        if let b64 = thumbBase64, b64 != lastThumbBase64 {
            lastThumbBase64 = b64
            if !b64.isEmpty, let data = Data(base64Encoded: b64) {
                contentView.thumbImage = NSImage(data: data)
            } else {
                contentView.thumbImage = nil
            }
        }
        contentView.needsDisplay = true
    }

    private func positionBottomCenterOnMouseScreen() {
        let mouseLoc = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { $0.frame.contains(mouseLoc) }) ?? NSScreen.main ?? NSScreen.screens.first
        guard let area = screen?.visibleFrame else { return }
        let x = area.minX + (area.width - panel.frame.width) / 2
        let y = area.minY + 32
        panel.setFrameOrigin(NSPoint(x: round(x), y: round(y)))
    }
}
