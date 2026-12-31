import Foundation

struct WorkCancelled: LocalizedError {
    var errorDescription: String? { "Обработка отменена. Подготовленные копии удалены." }
}

struct WorkProgress: Sendable {
    var stage: String
    var completed: Int64 = 0
    var total: Int64 = 0
    var savedFiles: Int?
}

final class WorkControl: @unchecked Sendable {
    private let lock = NSLock()
    private var cancelled = false
    private var savedFiles: Int?
    private var lastUpdate = Date.distantPast
    private let update: @Sendable (WorkProgress) -> Void

    init(update: @escaping @Sendable (WorkProgress) -> Void = { _ in }) { self.update = update }

    func cancel() { lock.lock(); cancelled = true; lock.unlock() }

    func setSavedFiles(_ count: Int) { lock.lock(); savedFiles = count; lock.unlock() }

    func check() throws {
        lock.lock()
        let value = cancelled
        lock.unlock()
        if value { throw WorkCancelled() }
    }

    func report(_ stage: String, completed: Int64 = 0, total: Int64 = 0, force: Bool = false) throws {
        try check()
        lock.lock()
        let now = Date()
        let saved = savedFiles
        let publish = force || now.timeIntervalSince(lastUpdate) >= 0.12
        if publish { lastUpdate = now }
        lock.unlock()
        if publish { update(WorkProgress(stage: stage, completed: completed, total: total, savedFiles: saved)) }
    }
}
