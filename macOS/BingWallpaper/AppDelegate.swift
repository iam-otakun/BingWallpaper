import Cocoa

// TODO: @2h4u create and add icon (app icon and menubar icon)

@main
class AppDelegate: NSObject, NSApplicationDelegate {
    private let menuController = MenuController()
    
    func applicationDidFinishLaunching(_ aNotification: Notification) {
        // Single-instance guard first, before any menu or window
        // work: copies of this app kept at different paths over
        // time could each register a login item, so macOS can
        // launch several instances at login — every extra instance
        // used to open its own Settings window and fight over the
        // shared state. Only one instance ever runs: a duplicate
        // launch asks the running instance to show itself (exactly
        // like a manual launch, unless the duplicate came from a
        // login item, which stays silent) and then terminates.
        if otherRunningInstance() != nil {
            if launchedAsLoginItem == false {
                postShowExistingInstanceNotification()
            }
            NSApp.terminate(nil)
            return
        }
        DistributedNotificationCenter.default().addObserver(
            self,
            selector: #selector(showExistingInstanceRequested),
            name: Self.showExistingInstanceNotification,
            object: nil
        )

        FileHandler.createWallpaperFolderIfNeeded()
        
        let updateManager = UpdateManager()
        updateManager.delegate = menuController
        updateManager.start()
        
        menuController.updateManager = updateManager
        menuController.setup()

        // Silent launch (2.0.1, Fred's call): starting the app —
        // manually or as a login item — only puts the icon in the
        // menu bar. Settings appears when the user asks for it:
        // from the menu, by reopening the running app, or when a
        // duplicate launch asks this instance to show itself.

        Task {
            await AppUpdateManager.checkForUpdate()
        }
    }
    
    /// Another already-running instance of this app (same bundle
    /// identifier, from any path on disk), if there is one.
    private func otherRunningInstance() -> NSRunningApplication? {
        guard let bundleID = Bundle.main.bundleIdentifier else { return nil }
        return NSRunningApplication
            .runningApplications(withBundleIdentifier: bundleID)
            .first { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
    }

    /// Posted by a duplicate launch so the instance already
    /// running shows itself, the way a manual launch does.
    private static var showExistingInstanceNotification: Notification.Name {
        Notification.Name((Bundle.main.bundleIdentifier ?? "com.otakun.BingWallpaper") + ".showExistingInstance")
    }

    private func postShowExistingInstanceNotification() {
        DistributedNotificationCenter.default().postNotificationName(
            Self.showExistingInstanceNotification,
            object: nil,
            userInfo: nil,
            deliverImmediately: true
        )
    }

    @objc private func showExistingInstanceRequested() {
        Task { @MainActor in
            menuController.showSettingsWc(sender: nil)
        }
    }

    /// `true` when macOS launched the app as a login item (the open
    /// application Apple event then carries the
    /// `keyAELaunchedAsLogInItem` parameter).
    private var launchedAsLoginItem: Bool {
        guard let event = NSAppleEventManager.shared().currentAppleEvent,
              event.eventID == AEEventID(kAEOpenApplication) else {
            return false
        }
        return event.paramDescriptor(forKeyword: keyAELaunchedAsLogInItem) != nil
    }
    
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        // Activating the already running app (Dock or Finder icon click)
        // brings Settings up, like a manual launch. Becoming active by
        // itself (e.g. after a login-item launch) must not.
        if flag == false {
            menuController.showSettingsWc(sender: nil)
        }
        return false
    }
    
    func applicationSupportsSecureRestorableState(_ app: NSApplication) -> Bool {
        return true
    }
    
    // MARK: - Core Data Saving and Undo support
    
    @IBAction func saveAction(_ sender: AnyObject?) {
        // Performs the save action for the application, which is to send the save: message to the application's managed object context. Any encountered errors are presented to the user.
        let context = Database.instance.persistentContainer.viewContext
        
        if !context.commitEditing() {
            NSLog("\(NSStringFromClass(type(of: self))) unable to commit editing before saving")
        }
        if context.hasChanges {
            do {
                try context.save()
            } catch {
                // Customize this code block to include application-specific recovery steps.
                NSApplication.shared.presentError(error as NSError)
            }
        }
    }
    
    func windowWillReturnUndoManager(window: NSWindow) -> UndoManager? {
        // Returns the NSUndoManager for the application. In this case, the manager returned is that of the managed object context for the application.
        return Database.instance.persistentContainer.viewContext.undoManager
    }
    
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        // Save changes in the application's managed object context before the application terminates.
        let context = Database.instance.persistentContainer.viewContext
        
        if !context.commitEditing() {
            NSLog("\(NSStringFromClass(type(of: self))) unable to commit editing to terminate")
            return .terminateCancel
        }
        
        if !context.hasChanges {
            return .terminateNow
        }
        
        do {
            try context.save()
        } catch {
            // Customize this code block to include application-specific recovery steps.
            let result = sender.presentError(error as NSError)
            if result {
                return .terminateCancel
            }
            
            let question = NSLocalizedString("Could not save changes while quitting. Quit anyway?", comment: "Quit without saves error question message")
            let info = NSLocalizedString("Quitting now will lose any changes you have made since the last successful save", comment: "Quit without saves error question info")
            let quitButton = NSLocalizedString("Quit anyway", comment: "Quit anyway button title")
            let cancelButton = NSLocalizedString("Cancel", comment: "Cancel button title")
            let alert = NSAlert()
            alert.messageText = question
            alert.informativeText = info
            alert.addButton(withTitle: quitButton)
            alert.addButton(withTitle: cancelButton)
            
            let answer = alert.runModal()
            if answer == .alertSecondButtonReturn {
                return .terminateCancel
            }
        }
        // If we got here, it is time to quit.
        return .terminateNow
    }
}
