import Foundation
import CoreGraphics
import ImageIO
import UniformTypeIdentifiers

public enum ImageThumb {
    public static func createJpegThumbnail(path: String, maxEdge: Int = 180, quality: CGFloat = 0.78) -> Data? {
        let url = URL(fileURLWithPath: path)
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
        let opts: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: max(32, maxEdge)
        ]
        guard let cgImg = CGImageSourceCreateThumbnailAtIndex(src, 0, opts as CFDictionary) else { return nil }

        let outData = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(
            outData as CFMutableData,
            UTType.jpeg.identifier as CFString,
            1,
            nil
        ) else {
            return nil
        }
        let encOpts: [CFString: Any] = [
            kCGImageDestinationLossyCompressionQuality: max(0.3, min(1.0, quality))
        ]
        CGImageDestinationAddImage(dest, cgImg, encOpts as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return outData as Data
    }
}
