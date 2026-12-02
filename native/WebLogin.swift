import AppKit
import WebKit

struct WebLoginRequest: Decodable { var outputPath: String; var cookies: [String:String] }

@MainActor
final class WebLoginApp: NSObject, NSApplicationDelegate, NSWindowDelegate, WKNavigationDelegate {
    var window: NSWindow!
    var web: WKWebView!
    var request: WebLoginRequest!
    let status = NSTextField(labelWithString: "在哔哩哔哩官网完成登录后，点击导入。密码只交给官方网页。")
    static let allowedCookies: Set<String> = ["SESSDATA","bili_jct","DedeUserID","DedeUserID__ckMd5","buvid3","buvid4","b_nut","sid","buvid_fp","b_lsid"]
    static func trusted(_ cookie: HTTPCookie) -> Bool {
        let domain = cookie.domain.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
        return (domain == "bilibili.com" || domain.hasSuffix(".bilibili.com")) && allowedCookies.contains(cookie.name)
    }
    static func trustedHost(_ host: String) -> Bool { ["bilibili.com","biliapi.net","biliapi.com","hdslb.com","geetest.com"].contains { host == $0 || host.hasSuffix("." + $0) } }
    func applicationDidFinishLaunching(_ notification: Notification) {
        do {
            guard CommandLine.arguments.count == 3 else { throw NSError(domain: "Login",code: 1) }
            request = try JSONDecoder().decode(WebLoginRequest.self,from: Data(contentsOf: URL(fileURLWithPath: CommandLine.arguments[2])))
            let config = WKWebViewConfiguration(); config.websiteDataStore = .nonPersistent()
            web = WKWebView(frame: .zero,configuration: config); web.navigationDelegate = self
            window = NSWindow(contentRect: NSRect(x:0,y:0,width:1050,height:760),styleMask:[.titled,.closable,.miniaturizable,.resizable],backing:.buffered,defer:false); window.delegate = self; window.title = "BiliDesk · 官方网页登录"; window.center()
            let root = window.contentView!; web.translatesAutoresizingMaskIntoConstraints = false; root.addSubview(web)
            let save = NSButton(title:"导入已登录会话",target:self,action:#selector(importSession)); save.translatesAutoresizingMaskIntoConstraints = false; root.addSubview(save)
            status.translatesAutoresizingMaskIntoConstraints = false; root.addSubview(status)
            NSLayoutConstraint.activate([web.leadingAnchor.constraint(equalTo:root.leadingAnchor),web.trailingAnchor.constraint(equalTo:root.trailingAnchor),web.topAnchor.constraint(equalTo:root.topAnchor),web.bottomAnchor.constraint(equalTo:root.bottomAnchor,constant:-56),save.trailingAnchor.constraint(equalTo:root.trailingAnchor,constant:-16),save.bottomAnchor.constraint(equalTo:root.bottomAnchor,constant:-12),status.leadingAnchor.constraint(equalTo:root.leadingAnchor,constant:16),status.trailingAnchor.constraint(lessThanOrEqualTo:save.leadingAnchor,constant:-12),status.centerYAnchor.constraint(equalTo:save.centerYAnchor)])
            let menu = NSMenu(); let item = NSMenuItem(); let appMenu = NSMenu(); appMenu.addItem(withTitle:"Quit",action:#selector(NSApplication.terminate(_:)),keyEquivalent:"q"); item.submenu = appMenu; menu.addItem(item); NSApp.mainMenu = menu
            window.makeKeyAndOrderFront(nil); NSApp.activate(ignoringOtherApps:true)
            Task { for (name,value) in request.cookies where Self.allowedCookies.contains(name) { if let cookie = HTTPCookie(properties:[.domain:".bilibili.com",.path:"/",.name:name,.value:value,.secure:"TRUE"]) { await web.configuration.websiteDataStore.httpCookieStore.setCookie(cookie) } }; web.load(URLRequest(url:URL(string: request.cookies["SESSDATA"] == nil ? "https://passport.bilibili.com/login" : "https://www.bilibili.com/")!)) }
        } catch { exit(1) }
    }
    @objc func importSession() {
        web.configuration.websiteDataStore.httpCookieStore.getAllCookies { [weak self] values in
            Task { @MainActor in
                guard let self else { return }; var cookies: [String:String] = [:]
                for cookie in values where Self.trusted(cookie) { cookies[cookie.name] = cookie.value }
                guard !(cookies["SESSDATA"] ?? "").isEmpty, !(cookies["bili_jct"] ?? "").isEmpty else { self.status.stringValue = "登录尚未完成，请先在官网确认登录。"; return }
                do { let data = try JSONSerialization.data(withJSONObject:cookies); let path = URL(fileURLWithPath:self.request.outputPath); try data.write(to:path,options:.atomic); try FileManager.default.setAttributes([.posixPermissions:0o600],ofItemAtPath:path.path); exit(0) }
                catch { self.status.stringValue = "会话保存失败，请重试。" }
            }
        }
    }
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = navigationAction.request.url, url.scheme == "https", let host = url.host?.lowercased() else { decisionHandler(.cancel); return }
        decisionHandler(Self.trustedHost(host) ? .allow : .cancel)
    }
    func windowWillClose(_ notification: Notification) { exit(1) }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}
