import Foundation
import PDFKit
import Vision
import CoreGraphics

func pdf(_ input: URL, redactor: Redactor) throws -> ProcessedFile {
    guard let original = PDFDocument(url: input), !original.isLocked, !original.isEncrypted,
          (1...100).contains(original.pageCount) else {
        throw Problem("Поддерживаются PDF без шифрования, от 1 до 100 страниц.")
    }
    let directory = try temporaryFolder()
    defer { try? FileManager.default.removeItem(at: directory) }
    let target = directory.appendingPathComponent("result.pdf")
    guard let output = CGContext(target as CFURL, mediaBox: nil, nil) else {
        throw Problem("Не удалось создать PDF.")
    }
    var closed = false
    defer { if !closed { output.closePDF() } }
    var maskCount = 0
    var noText: [Int] = []
    var noOCR: [Int] = []
    var expectedSizes: [CGSize] = []
    for index in 0..<original.pageCount {
        try redactor.control?.check()
        let pageNumber = index + 1
        let page = try autoreleasepool {
            guard let page = original.page(at: index), let source = page.pageRef else {
                throw Problem("Не удалось прочитать страницу PDF №\(pageNumber).")
            }
            let result = try renderPDFPage(page, source: source, number: pageNumber, redactor: redactor)
            var box = CGRect(origin: .zero, size: result.size)
            let boxData = Data(bytes: &box, count: MemoryLayout<CGRect>.size)
            output.beginPDFPage([kCGPDFContextMediaBox as String: boxData] as CFDictionary)
            output.draw(result.image, in: box)
            output.endPDFPage()
            return (result.size, result.masks, result.sawText, result.usedOCR)
        }
        expectedSizes.append(page.0)
        maskCount += page.1
        if !page.2 { noText.append(pageNumber) }
        if !page.3 { noOCR.append(pageNumber) }
    }
    output.closePDF()
    closed = true

    let size = try target.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
    guard size > 0, size <= 96 * 1024 * 1024, let checked = PDFDocument(url: target),
          checked.pageCount == expectedSizes.count else {
        throw Problem("Результат PDF слишком велик или не прошёл проверку.")
    }
    for (index, size) in expectedSizes.enumerated() {
        guard let page = checked.page(at: index), page.numberOfCharacters == 0,
              page.annotations.isEmpty, page.bounds(for: .mediaBox).size == size else {
            throw Problem("Проверка структуры выходного PDF не пройдена.")
        }
    }
    redactor.countMasks(maskCount)
    let notes = ["PDF сохранён как изображения страниц. Исходный текстовый слой, аннотации и вложения отсутствуют."]
    var issues = noText.isEmpty ? [] : ["На страницах \(noText.map(String.init).joined(separator: ", ")) текст не распознан. Нужна ручная проверка."]
    if !noOCR.isEmpty { issues.append("На страницах \(noOCR.map(String.init).joined(separator: ", ")) OCR недоступен. Проверен текстовый слой, изображения требуют ручной проверки.") }
    return ProcessedFile(data: try Data(contentsOf: target), unverified: issues, notes: notes)
}

private func renderPDFPage(_ page: PDFPage, source: CGPDFPage, number: Int, redactor: Redactor) throws
    -> (image: CGImage, size: CGSize, masks: Int, sawText: Bool, usedOCR: Bool) {
    let crop = source.getBoxRect(.cropBox)
    let rotated = abs(source.rotationAngle % 180) == 90
    let size = rotated ? CGSize(width: crop.height, height: crop.width) : crop.size
    guard size.width.isFinite, size.height.isFinite, size.width >= 1, size.height >= 1,
          size.width <= 2_500, size.height <= 2_500 else {
        throw Problem("Неподдерживаемый размер страницы PDF №\(number).")
    }
    let scale = min(2.5, sqrt(10_000_000 / (size.width * size.height)))
    let width = Int(ceil(size.width * scale))
    let height = Int(ceil(size.height * scale))
    let pixels = CGRect(x: 0, y: 0, width: width, height: height)
    let colors = CGColorSpaceCreateDeviceRGB()
    guard let bitmap = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                                 bytesPerRow: 0, space: colors, bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else {
        throw Problem("Не удалось подготовить изображение страницы PDF №\(number).")
    }
    let transform = source.getDrawingTransform(.cropBox, rect: pixels, rotate: 0, preserveAspectRatio: true)
    bitmap.setFillColor(gray: 1, alpha: 1)
    bitmap.fill(pixels)
    bitmap.saveGState()
    bitmap.concatenate(transform)
    bitmap.drawPDFPage(source)
    bitmap.restoreGState()
    var masks: [CGRect] = []
    var unmapped: [String] = []
    let text = page.string ?? ""
    let string = text as NSString
    for range in redactor.ranges(in: text) {
        if NSMaxRange(range) > page.numberOfCharacters {
            unmapped.append(string.substring(with: range))
            continue
        }
        guard let selection = page.selection(for: range),
              selection.string == string.substring(with: range) else {
            unmapped.append(string.substring(with: range))
            continue
        }
        let bounds = selection.selectionsByLine().map {
            $0.bounds(for: page).applying(transform).insetBy(dx: -3, dy: -3).intersection(pixels)
        }.filter { !$0.isNull && !$0.isEmpty }
        if bounds.isEmpty { unmapped.append(string.substring(with: range)) }
        masks += bounds
    }

    guard let before = bitmap.makeImage() else { throw Problem("Не удалось прочитать изображение страницы PDF.") }
    let hasTextLayer = !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    let observed = try? recognizePDF(before)
    guard observed != nil || hasTextLayer else {
        throw Problem("OCR недоступен, а на странице PDF №\(number) нет текстового слоя.")
    }
    for observation in observed ?? [] {
        guard let candidate = observation.topCandidates(1).first else { continue }
        let line = candidate.string
        let ranges = redactor.ranges(in: line)
        if ranges.isEmpty { continue }
        for range in ranges {
            let bound = Range(range, in: line).flatMap { try? candidate.boundingBox(for: $0) }?.boundingBox
            let mask = VNImageRectForNormalizedRect(bound ?? observation.boundingBox, width, height)
                .insetBy(dx: -5, dy: -5).intersection(pixels)
            if !mask.isNull && !mask.isEmpty && !masks.contains(where: { $0.insetBy(dx: -3, dy: -3).contains(mask) }) {
                masks.append(mask)
            }
        }
    }
    for value in unmapped {
        // A hidden text layer is discarded, but a visible match without coordinates is ambiguous.
        let candidates = (observed ?? []).filter { $0.topCandidates(1).first?.string.range(of: value, options: .literal) != nil }
        guard !candidates.isEmpty else {
            throw Problem("Не удалось надёжно определить область замены на странице PDF №\(number).")
        }
        for item in candidates {
            masks.append(VNImageRectForNormalizedRect(item.boundingBox, width, height).insetBy(dx: -6, dy: -6))
        }
    }
    bitmap.setFillColor(gray: 0, alpha: 1)
    for mask in masks { bitmap.fill(mask.integral) }
    guard let image = bitmap.makeImage() else { throw Problem("Не удалось сохранить изображение страницы PDF.") }
    let reread = observed == nil || masks.isEmpty ? observed : try? recognizePDF(image)
    if reread?.contains(where: { $0.topCandidates(1).first.map { redactor.hasMatch($0.string) } == true }) == true {
        throw Problem("После замены на странице PDF №\(number) осталось совпадение.")
    }
    guard reread != nil || hasTextLayer else {
        throw Problem("Не удалось повторно проверить изображение страницы PDF №\(number).")
    }
    return (image, size, masks.count, hasTextLayer || !(observed ?? []).isEmpty, reread != nil)
}

private func recognizePDF(_ image: CGImage) throws -> [VNRecognizedTextObservation] {
    let request = VNRecognizeTextRequest()
    request.recognitionLevel = .accurate
    request.usesLanguageCorrection = false
    if #unavailable(macOS 14) { request.usesCPUOnly = true }
    let supported = (try? request.supportedRecognitionLanguages()) ?? []
    let languages = ["en-US", "ru-RU"].filter(supported.contains)
    if !languages.isEmpty { request.recognitionLanguages = languages }
    try VNImageRequestHandler(cgImage: image, options: [:]).perform([request])
    return request.results ?? []
}
