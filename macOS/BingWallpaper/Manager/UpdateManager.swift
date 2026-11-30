import Foundation
import AppKit
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Update.rawValue
)

protocol UpdateManagerDelegate: AnyObject {
    @MainActor
    func downloadedNewImage()
}

enum UpdateOutcome {
    case updated
    case upToDate
    case failed
}

final class UpdateManager: @unchecked Sendable {
    private static let ACTIVITY_IDENTIFIER = "com.2h4u.BingWallpaper.update"

    weak var delegate: UpdateManagerDelegate?
    private let settings = Settings()
    private var activity: NSBackgroundActivityScheduler?
    private var pendingCompletion: NSBackgroundActivityScheduler.CompletionHandler?
    private var consecutiveFailures = 0
    private var latestQueuedTask: Task<Void, Never>?

    private static let RETRY_BASE_INTERVAL: TimeInterval = 30
    private static let RETRY_MAX_INTERVAL: TimeInterval = 30 * 60

    @MainActor
    func start() {
        setupObserver()
        doUpdateOrScheduleActivity()
    }

    @MainActor
    private func doUpdateOrScheduleActivity() {
        if UpdateScheduleManager.isUpdateNecessary() {
            update()
            return
        }

        scheduleNextActivity()
    }

    @MainActor
    private func scheduleNextActivity(overrideInterval: TimeInterval? = nil) {
        let nextFetchInterval = overrideInterval ?? UpdateScheduleManager.nextFetchTimeInterval()
        logger.info("Next update at \(Date().addingTimeInterval(nextFetchInterval), privacy: .public)")

        activity?.invalidate()

        let scheduler = NSBackgroundActivityScheduler(identifier: UpdateManager.ACTIVITY_IDENTIFIER)
        scheduler.repeats = false
        scheduler.interval = nextFetchInterval
        scheduler.tolerance = min(nextFetchInterval / 2, 60 * 30)
        scheduler.qualityOfService = .utility
        scheduler.schedule { completion in
            Task { @MainActor [weak self] in
                guard let self = self else {
                    completion(.finished)
                    return
                }
                self.pendingCompletion = completion
                self.update()
            }
        }

        activity = scheduler
    }
        
    @MainActor
    private func cleanup() {
        // TODO: @2h4u: find entries with same startDate and remove them
        // TODO: @2h4u: probably do this in a migration function in appdelegate
        
        guard let oldestDateStringToKeep = settings.oldestDateStringToKeep() else { return }
        // The pinned picture is exempt from cleanup while stick is on.
        let pinnedStartDate = settings.stickWithCurrentPicture ? settings.currentImageStartDate : nil
        try? Database.instance.deleteImageDescriptors(olderThan: oldestDateStringToKeep, exceptStartDate: pinnedStartDate)
        let pinnedFileName = pinnedStartDate.map { settings.storedFileName(forStartDate: $0) ?? ($0 + ".jpg") }
        FileHandler.deleteOldImages(oldestDateStringToKeep: oldestDateStringToKeep, exceptFileName: pinnedFileName)
        settings.removeStoredFileNames(olderThan: oldestDateStringToKeep, exceptStartDate: pinnedStartDate)
    }
    
    private func setupObserver() {
        NSWorkspace.shared.notificationCenter.addObserver(
            self,
            selector: #selector(receiveSleepNote),
            name: NSWorkspace.willSleepNotification,
            object: nil
        )
        
        NSWorkspace.shared.notificationCenter.addObserver(
            self,
            selector: #selector(receiveWakeNote),
            name: NSWorkspace.didWakeNotification,
            object: nil
        )
    }
    
    @MainActor
    @objc func update() {
        update(completion: nil)
    }

    // Updates and database resets are serialized through one queue: a
    // new call waits for the work ahead of it instead of overlapping it.
    // Overlapping an update with a reset used to let the reset delete
    // descriptors the running update was still holding, and the update
    // then crashed touching one of the deleted objects.
    @MainActor
    func update(completion: (@MainActor (UpdateOutcome) -> Void)?) {
        enqueueSerialized { [weak self] in
            await self?.performUpdate(completion: completion)
        }
    }

    // Deletes every stored descriptor and refills the database, queued
    // behind any update still running so the deletion can never land
    // while another run is using the descriptors. The completion
    // receives nil on success or the deletion error on failure.
    @MainActor
    func resetDatabaseAndUpdate(completion: @escaping @MainActor (Error?) -> Void) {
        enqueueSerialized { [weak self] in
            guard let self = self else {
                completion(nil)
                return
            }
            logger.info("Resetting Database...")
            let dateFormatter = DateFormatter()
            dateFormatter.dateFormat = "yyyyMMdd"
            do {
                try Database.instance.deleteImageDescriptors(olderThan: dateFormatter.string(from: Date()))
            } catch {
                logger.error("Failed resetting Database: \(error.localizedDescription, privacy: .public)")
                completion(error)
                return
            }
            await self.performUpdate(completion: nil)
            completion(nil)
        }
    }

    @MainActor
    private func enqueueSerialized(_ operation: @escaping @MainActor () async -> Void) {
        let previous = latestQueuedTask
        latestQueuedTask = Task {
            await previous?.value
            await operation()
        }
    }

    // 2.0.6: fetch the en-US, zh-CN and local-market entry lists once
    // per update and store their copyright texts on the descriptors
    // they match. The filename resolver already fetched these markets
    // per picture and threw the texts away; the primary feed alone
    // stores only one language (whichever Bing guessed from the exit
    // IP), which is why the menu title used to ignore the file-name
    // format entirely. Best-effort: a failed fetch simply leaves the
    // stored texts untouched.
    private func captureMarketCopyrights() async {
        func fetch(_ numberOfImages: Int, _ market: String) async -> [DownloadManager.ImageEntry] {
            (try? await DownloadManager.downloadImageEntries(numberOfImages: numberOfImages, market: market)) ?? []
        }
        async let en = fetch(8, "en-US")
        async let zh = fetch(9, "zh-CN")
        let localMarket = FileNameResolver.localMarket()
        async let local = (localMarket == "en-US" || localMarket == "zh-CN") ? [] : fetch(8, localMarket)
        let enEntries = await en
        let zhEntries = await zh
        var localEntries = await local
        if localMarket == "en-US" { localEntries = enEntries }
        if localMarket == "zh-CN" { localEntries = zhEntries }
        await Database.instance.storeMarketCopyrights(en: enEntries, zh: zhEntries, local: localEntries)
    }

    @MainActor
    private func performUpdate(completion: (@MainActor (UpdateOutcome) -> Void)?) async {
        logger.info("Updating")

        let imageEntries: [DownloadManager.ImageEntry]
        do {
            imageEntries = try await DownloadManager.downloadImageEntries(numberOfImages: 8)
        } catch {
            logger.error("Failed to download image entries with error: \(error.localizedDescription, privacy: .public)")
            let pending = pendingCompletion
            pendingCompletion = nil
            pending?(.deferred)
            scheduleRetryAfterFailure()
            completion?(.failed)
            return
        }

        let descriptors = Database.instance.updateImageDescriptors(from: imageEntries)

        await captureMarketCopyrights()

        let newDescriptors = descriptors
            .filter { $0.image.isOnDisk() == false }

        var successfulDownloads = 0
        for descriptor in newDescriptors {
            // Copy the URL out before the await: the error log below used
            // to read it off the descriptor after a failed download,
            // which is exactly the access that crashed when the
            // descriptor had been deleted in the meantime.
            let imageUrl = descriptor.imageUrl
            do {
                try await descriptor.image.downloadAndSaveToDisk()
                successfulDownloads += 1
            } catch {
                logger.error("Failed to download and store image \(imageUrl, privacy: .public) with error: \(error.localizedDescription, privacy: .public)")
            }
        }

        settings.lastUpdate = Date()
        consecutiveFailures = 0
        cleanup()
        if newDescriptors.isEmpty == false {
            delegate?.downloadedNewImage()
        }

        let pending = pendingCompletion
        pendingCompletion = nil
        pending?(.finished)

        scheduleNextActivity()

        if let completion = completion {
            let outcome: UpdateOutcome
            if newDescriptors.isEmpty {
                outcome = .upToDate
            } else if successfulDownloads > 0 {
                outcome = .updated
            } else {
                outcome = .failed
            }
            completion(outcome)
        }
    }

    @MainActor
    private func scheduleRetryAfterFailure() {
        consecutiveFailures += 1
        let exponent = min(consecutiveFailures - 1, 10)
        let backoff = min(
            UpdateManager.RETRY_BASE_INTERVAL * pow(2.0, Double(exponent)),
            UpdateManager.RETRY_MAX_INTERVAL
        )
        logger.info("Update failed (\(self.consecutiveFailures, privacy: .public) in a row), retrying in \(backoff, privacy: .public)s")
        scheduleNextActivity(overrideInterval: backoff)
    }
    
    @MainActor
    @objc func receiveSleepNote(note: NSNotification) {
        activity?.invalidate()
    }

    @MainActor
    @objc func receiveWakeNote(note: NSNotification) {
        doUpdateOrScheduleActivity()
    }
}
