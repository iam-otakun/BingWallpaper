//
//  Database.swift
//  BingWallpaper
//
//  Created by Laurenz Lazarus on 24.03.24.
//

import Foundation
import Cocoa
import OSLog

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Database.rawValue
)

class Database {
    static let instance = Database()
    
    private init() { }
    
    @MainActor
    func allImageDescriptors() -> [ImageDescriptor] {
        let fetchRequest = NSFetchRequest<ImageDescriptor>(entityName: "ImageDescriptor")
        
        do {
            return try persistentContainer.viewContext
                .fetch(fetchRequest)
                .sorted()
        } catch let error as NSError {
            logger.error("Could not fetch. \(error, privacy: .public), \(error.userInfo, privacy: .public)")
            return []
        }
    }
    
    @MainActor
    func deleteImageDescriptors(olderThan oldestDateStringToKeep: String, exceptStartDate: String? = nil) throws {
        let managedContext = persistentContainer.viewContext

        allImageDescriptors()
            .filter { $0.startDate <= oldestDateStringToKeep && $0.startDate != exceptStartDate }
            .forEach { managedContext.delete($0) }
        
        try managedContext.save()
    }
    
    @MainActor
    func updateImageDescriptors(from imageEntries: [DownloadManager.ImageEntry]) -> [ImageDescriptor] {
        let managedContext = persistentContainer.viewContext
        let preservedStartDates = allImageDescriptors()
            .map { $0.startDate }
        
        let imageDescriptors = imageEntries
            .filter { imageEntry in preservedStartDates.contains(imageEntry.startdate) == false }
            .map { image -> ImageDescriptor in
                ImageDescriptor.instantiate(from: image, in: managedContext)
            }
        
        do {
            try managedContext.save()
        } catch let error as NSError {
            logger.error("Could not save. \(error, privacy: .public), \(error.userInfo, privacy: .public)")
        }
        
        return imageDescriptors
    }
    
    
    // MARK: - Core Data stack
    
    private func entityDescription() -> NSEntityDescription {
        let entity = NSEntityDescription()
        entity.name = "ImageDescriptor"
        entity.managedObjectClassName = NSStringFromClass(ImageDescriptor.self)
        
        // Attributes
        let startDateAttr = NSAttributeDescription()
        startDateAttr.name = "startDate"
        startDateAttr.attributeType = .stringAttributeType
        startDateAttr.isOptional = false
        
        let endDateAttr = NSAttributeDescription()
        endDateAttr.name = "endDate"
        endDateAttr.attributeType = .stringAttributeType
        endDateAttr.isOptional = false
        
        let imageUrlAttr = NSAttributeDescription()
        imageUrlAttr.name = "imageUrl"
        imageUrlAttr.attributeType = .URIAttributeType
        imageUrlAttr.isOptional = false
        
        let descriptionStringAttr = NSAttributeDescription()
        descriptionStringAttr.name = "descriptionString"
        descriptionStringAttr.attributeType = .stringAttributeType
        descriptionStringAttr.isOptional = false
        
        let copyrightUrlAttr = NSAttributeDescription()
        copyrightUrlAttr.name = "copyrightUrl"
        copyrightUrlAttr.attributeType = .URIAttributeType
        copyrightUrlAttr.isOptional = false

        // 2.0.6: per-market copyright texts (optional, so the store
        // migrates lightly from the pre-2.0.6 model).
        let copyrightEnAttr = NSAttributeDescription()
        copyrightEnAttr.name = "copyrightEn"
        copyrightEnAttr.attributeType = .stringAttributeType
        copyrightEnAttr.isOptional = true

        let copyrightZhAttr = NSAttributeDescription()
        copyrightZhAttr.name = "copyrightZh"
        copyrightZhAttr.attributeType = .stringAttributeType
        copyrightZhAttr.isOptional = true

        let copyrightLocalAttr = NSAttributeDescription()
        copyrightLocalAttr.name = "copyrightLocal"
        copyrightLocalAttr.attributeType = .stringAttributeType
        copyrightLocalAttr.isOptional = true

        entity.properties = [
            startDateAttr,
            endDateAttr,
            imageUrlAttr,
            descriptionStringAttr,
            copyrightUrlAttr,
            copyrightEnAttr,
            copyrightZhAttr,
            copyrightLocalAttr
        ]
        
        return entity
    }
    
    private func managedObjectModel() -> NSManagedObjectModel {
        let model = NSManagedObjectModel()
        model.entities = [entityDescription()]
        return model
    }
    
    /// 2.0.6: store the per-market copyright texts for every
    /// descriptor those markets still serve, matched by the OHR image
    /// key, so the menu title can follow the file-name format at
    /// display time. Best-effort: only fields that actually change
    /// are written, and a descriptor the markets no longer serve
    /// keeps whatever it already has — the same "fixed at download
    /// time" rule the file names follow.
    @MainActor
    func storeMarketCopyrights(en: [DownloadManager.ImageEntry], zh: [DownloadManager.ImageEntry], local: [DownloadManager.ImageEntry]) {
        let managedContext = persistentContainer.viewContext

        func entry(in entries: [DownloadManager.ImageEntry], forKey key: String) -> DownloadManager.ImageEntry? {
            entries.first {
                FileNameResolver.imageKey(from: $0.url) == key ||
                FileNameResolver.imageKey(from: "https://www.bing.com" + $0.url) == key
            }
        }

        var changed = false
        for descriptor in allImageDescriptors() {
            guard let key = FileNameResolver.imageKey(from: descriptor.imageUrl.absoluteString) else { continue }
            if let e = entry(in: en, forKey: key), descriptor.copyrightEn != e.copyright {
                descriptor.copyrightEn = e.copyright
                changed = true
            }
            if let e = entry(in: zh, forKey: key), descriptor.copyrightZh != e.copyright {
                descriptor.copyrightZh = e.copyright
                changed = true
            }
            if let e = entry(in: local, forKey: key), descriptor.copyrightLocal != e.copyright {
                descriptor.copyrightLocal = e.copyright
                changed = true
            }
        }

        if changed {
            do {
                try managedContext.save()
            } catch let error as NSError {
                logger.error("Could not save market copyrights. \(error, privacy: .public), \(error.userInfo, privacy: .public)")
            }
        }
    }

    lazy var persistentContainer: NSPersistentContainer = {
        let container = NSPersistentContainer(name: "DataModel", managedObjectModel: managedObjectModel())

        // The model is built in code; adding the optional 2.0.6
        // attributes changes its hash, so existing stores need
        // automatic lightweight migration instead of failing to open.
        if let description = container.persistentStoreDescriptions.first {
            description.shouldMigrateStoreAutomatically = true
            description.shouldInferMappingModelAutomatically = true
        }

        container.loadPersistentStores(completionHandler: { _, error in
            if let error = error as NSError? {
                fatalError("Unresolved error \(error), \(error.userInfo)")
            }
        })
        return container
    }()
}
