import Cocoa
import OSLog
import ServiceManagement

private let logger = Logger(
    subsystem: Logging.subsystem,
    category: Logging.Category.Settings.rawValue
)

protocol SettingsVcDelegate: AnyObject {
    @MainActor
    func showMenuBarIcon()
    @MainActor
    func hideMenuBarIcon()
}

class SettingsVc: NSViewController {
    @IBOutlet var launchAtLoginCheckBox: NSButton!
    @IBOutlet weak var hideMenuBarIconCheckBox: NSButton!
    @IBOutlet var imagePathButton: NSButton!
    @IBOutlet weak var keepImagesSlider: NSSlider!
    @IBOutlet weak var keepImagesTextField: NSTextField!
    @IBOutlet weak var fileNameFormatEnglishButton: NSButton!
    @IBOutlet weak var fileNameFormatBilingualButton: NSButton!
    @IBOutlet weak var fileNameFormatLocalButton: NSButton!
    
    private let settings = Settings()
    weak var delegate: SettingsVcDelegate?
    weak var updateManager: UpdateManager?

    private var uiLanguagePopup: NSPopUpButton?
    private static let uiLanguageCodes = ["", "zh-Hans", "en"]
    
    // MARK: - Lifecycle
    
    override func viewDidLoad() {
        super.viewDidLoad()
        refreshLaunchAtLoginCheckbox()
        hideMenuBarIconCheckBox.state = settings.hideMenuBarIcon ? .on : .off
        imagePathButton.title = settings.imageDownloadPath.path
        imagePathButton.toolTip = imagePathButton.title
        keepImagesSlider.integerValue = settings.keepImageDuration
        setKeepImagesText()
        refreshFileNameFormatButtons()
        setupUILanguageRow()
    }

    override func viewWillAppear() {
        super.viewWillAppear()
        refreshLaunchAtLoginCheckbox()
    }

    // MARK: - Actions

    @IBAction func launchAtLoginAction(_ sender: NSButton) {
        let newState = sender.state == .on
        do {
            try settings.setLaunchAtLogin(newState)
        } catch {
            logger.error("Failed to toggle launch-at-login: \(String(describing: error), privacy: .public)")
            refreshLaunchAtLoginCheckbox()
            presentLaunchAtLoginError(error)
            return
        }

        // Sync the checkbox to the real status 
        refreshLaunchAtLoginCheckbox()

        if newState, settings.launchAtLoginRequiresApproval {
            promptToApproveLoginItem()
        }
    }
    
    @IBAction func hideMenuBarIconCheckBoxAction(_ sender: NSButton) {
        let newState = sender.state == .on
        settings.hideMenuBarIcon = newState
        if newState == true {
            delegate?.hideMenuBarIcon()
        } else {
            delegate?.showMenuBarIcon()
        }
    }
    
    @IBAction func imagePathButtonAction(_ sender: NSButton) {
        let dialog = NSOpenPanel()
        dialog.showsResizeIndicator = true
        dialog.showsHiddenFiles = false
        dialog.allowsMultipleSelection = false
        dialog.canChooseDirectories = true
        
        if dialog.runModal() == NSApplication.ModalResponse.OK {
            guard let result = dialog.url else { return }
            settings.imageDownloadPath = result
            imagePathButton.title = result.path
            imagePathButton.toolTip = result.path
        }
    }
    
    @IBAction func keepImagesSliderAction(_ sender: NSSlider) {
        settings.keepImageDuration = sender.integerValue
        setKeepImagesText()
    }

    @IBAction func fileNameFormatAction(_ sender: NSButton) {
        guard let format = FileNameFormat(rawValue: sender.tag) else { return }
        settings.fileNameFormat = format
        refreshFileNameFormatButtons()
    }
    
    @IBAction func resetDatabaseButtonAction(_ sender: NSButton) {
        guard let updateManager = updateManager else { return }
        // The button greys out while the reset (and the refill update it
        // triggers) is queued or running, and comes back when everything
        // is done. No success dialog by design; failures still alert.
        sender.isEnabled = false
        updateManager.resetDatabaseAndUpdate { [weak sender] error in
            sender?.isEnabled = true
            guard let error = error else { return }
            let alert = NSAlert()
            alert.messageText = NSLocalizedString("Failed to reset Database", comment: "Alert title")
            alert.informativeText = error.localizedDescription
            let updateButton = alert.addButton(withTitle: NSLocalizedString("Ok", comment: "Button"))
            alert.alertStyle = .informational
            alert.window.defaultButtonCell = updateButton.cell as? NSButtonCell
            alert.runModal()
        }
    }
    
    // MARK: - Private

    private func refreshLaunchAtLoginCheckbox() {
        launchAtLoginCheckBox.state = settings.launchAtLogin ? .on : .off
    }

    private func refreshFileNameFormatButtons() {
        let format = settings.fileNameFormat
        fileNameFormatEnglishButton?.state = format == .english ? .on : .off
        fileNameFormatBilingualButton?.state = format == .bilingual ? .on : .off
        fileNameFormatLocalButton?.state = format == .local ? .on : .off
    }

    /// The interface-language row (2.0.7) is added in code just
    /// below the file-name-format radios — the pane itself lives
    /// in the storyboard. The Reset button's top constraint is
    /// re-chained through the new row, so the window grows by the
    /// row's height and every storyboard control keeps its place.
    private func setupUILanguageRow() {
        guard let anchor = fileNameFormatLocalButton else { return }
        let label = NSTextField(labelWithString: NSLocalizedString("Interface language:", comment: "Settings label"))
        label.alignment = .right
        label.translatesAutoresizingMaskIntoConstraints = false
        let popup = NSPopUpButton()
        popup.addItems(withTitles: [
            NSLocalizedString("Follow system", comment: "Interface language option"),
            "简体中文",
            "English"
        ])
        popup.target = self
        popup.action = #selector(uiLanguageChanged(_:))
        popup.translatesAutoresizingMaskIntoConstraints = false
        popup.selectItem(at: Self.uiLanguageCodes.firstIndex(of: settings.uiLanguage) ?? 0)
        view.addSubview(label)
        view.addSubview(popup)
        uiLanguagePopup = popup

        var constraints: [NSLayoutConstraint] = [
            popup.topAnchor.constraint(equalTo: anchor.bottomAnchor, constant: 14),
            popup.leadingAnchor.constraint(equalTo: view.leadingAnchor, constant: 202),
            popup.widthAnchor.constraint(equalToConstant: 170),
            label.trailingAnchor.constraint(equalTo: popup.leadingAnchor, constant: -4),
            label.centerYAnchor.constraint(equalTo: popup.centerYAnchor),
            label.widthAnchor.constraint(equalToConstant: 128)
        ]
        if let reset = findButton(action: #selector(resetDatabaseButtonAction(_:))) {
            for c in view.constraints where (c.firstItem as? NSView) == reset && c.firstAttribute == .top {
                c.isActive = false
            }
            constraints.append(reset.topAnchor.constraint(equalTo: popup.bottomAnchor, constant: 16))
        }
        NSLayoutConstraint.activate(constraints)
    }

    private func findButton(action: Selector) -> NSButton? {
        var found: NSButton?
        func walk(_ v: NSView) {
            if found != nil { return }
            if let b = v as? NSButton, b.action == action, b.target === self { found = b; return }
            for s in v.subviews { walk(s) }
        }
        walk(view)
        return found
    }

    /// The interface language takes effect through the standard
    /// AppleLanguages default — the same mechanism as the system's
    /// own per-app language choice — which is read at launch, so
    /// the app relaunches itself.
    @objc private func uiLanguageChanged(_ sender: NSPopUpButton) {
        let code = Self.uiLanguageCodes[max(0, min(sender.indexOfSelectedItem, Self.uiLanguageCodes.count - 1))]
        guard code != settings.uiLanguage else { return }
        settings.uiLanguage = code
        if code.isEmpty {
            UserDefaults.standard.removeObject(forKey: "AppleLanguages")
        } else {
            UserDefaults.standard.set([code], forKey: "AppleLanguages")
        }
        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/bin/sh")
        task.arguments = ["-c", "sleep 1; open \"\(Bundle.main.bundlePath)\""]
        try? task.run()
        NSApp.terminate(nil)
    }

    private func promptToApproveLoginItem() {
        let alert = NSAlert()
        alert.messageText = NSLocalizedString("Approve BingWallpaper in Login Items", comment: "Alert title")
        alert.informativeText = NSLocalizedString("BingWallpaper has been added to your Login Items but macOS needs your approval before it can launch at login. Open System Settings to confirm it.", comment: "Alert text")
        alert.alertStyle = .informational
        let openButton = alert.addButton(withTitle: NSLocalizedString("Open Login Items", comment: "Button"))
        alert.addButton(withTitle: NSLocalizedString("Later", comment: "Button"))
        alert.window.defaultButtonCell = openButton.cell as? NSButtonCell

        if alert.runModal() == .alertFirstButtonReturn {
            SMAppService.openSystemSettingsLoginItems()
        }
    }

    private func presentLaunchAtLoginError(_ error: Error) {
        let alert = NSAlert()
        alert.messageText = NSLocalizedString("Couldn't update Launch at Login", comment: "Alert title")
        alert.informativeText = error.localizedDescription
        alert.alertStyle = .warning
        alert.addButton(withTitle: NSLocalizedString("Ok", comment: "Button"))
        alert.runModal()
    }

    private func setKeepImagesText() {
        guard let keepImageDuration = KeepImageDuration(rawValue: settings.keepImageDuration) else { return }
        
        switch keepImageDuration {
        case .five, .ten, .fifty, .onehundred:
            keepImagesTextField.stringValue = String(format: NSLocalizedString("Keep last %@ images:", comment: "Settings label; %@ is a number"), keepImageDuration.text)
        case .infinite:
            keepImagesTextField.stringValue = NSLocalizedString("Keep all images forever:", comment: "Settings label")
        }
    }
}

enum KeepImageDuration: Int {
    case five
    case ten
    case fifty
    case onehundred
    case infinite
    
    var text: String {
        switch self {
        case .five:
            return "5"
        case .ten:
            return "10"
        case .fifty:
            return "50"
        case .onehundred:
            return "100"
        case .infinite:
            return "∞"
        }
    }
}
