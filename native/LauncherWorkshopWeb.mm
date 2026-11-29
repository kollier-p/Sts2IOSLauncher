// Embedded by HostGate.mm. Shows the real Steam Workshop website and turns its
// Subscribe buttons into launcher installs for the active profile.
#import <WebKit/WebKit.h>

static NSString *const LauncherWorkshopHome = @"https://steamcommunity.com/app/2868840/workshop/";

// Runs in every Steam Community frame. A capture-phase click listener sees the
// Subscribe button before Steam's own onclick handler, so subscribing never
// reaches Steam; the item ID goes to the launcher instead.
static NSString *const LauncherWorkshopScript = @"(function(){"
    "if(window.__sts2Workshop)return;window.__sts2Workshop=true;"
    "var selector='#SubscribeItemBtn,[onclick*=\"SubscribeItem\"],[onclick*=\"SubscribeCollectionItem\"]';"
    "function itemId(el){"
        "var m=(el.getAttribute('onclick')||'').match(/Subscribe(?:Collection)?Item\\(\\s*'?(\\d+)/);"
        "if(m)return m[1];"
        "try{return new URL(location.href).searchParams.get('id');}catch(e){return null;}"
    "}"
    "window.__sts2Installed=window.__sts2Installed||{};"
    "var style=document.createElement('style');"
    "style.textContent='.sts2-badge{position:absolute;top:6px;left:6px;z-index:20;background:#5c7e10;color:#fff;"
        "font:bold 12px Arial,sans-serif;padding:3px 7px;border-radius:3px;box-shadow:0 1px 4px rgba(0,0,0,.7);pointer-events:none}"
        ".sts2-tile{outline:3px solid #a4d007!important;outline-offset:-3px;position:relative}"
        ".sts2-title-badge{display:inline-block;margin-left:10px;vertical-align:middle;background:#5c7e10;color:#fff;"
        "font:bold 13px Arial,sans-serif;padding:3px 8px;border-radius:3px}';"
    "(document.head||document.documentElement).appendChild(style);"
    "function linkId(a){var m=(a.getAttribute('href')||'').match(/filedetails\\/?\\?(?:[^#]*&)?id=(\\d+)/);return m?m[1]:null;}"
    "function relabel(){"
        "var map=window.__sts2Installed;"
        "document.querySelectorAll(selector).forEach(function(el){"
            "var id=itemId(el);var installed=id&&map[id];"
            "var label=installed?'Reinstall in launcher':'Install in launcher';"
            "if(el.dataset.sts2===label)return;el.dataset.sts2=label;"
            "var text=el.querySelector('.subscribeText')||el.querySelector('span');"
            "if(text)text.textContent=label;"
            "el.title='Download this item into the STS2 Launcher';"
        "});"
        "var seen=new Set();"
        "document.querySelectorAll('a[href*=\"filedetails\"]').forEach(function(a){"
            "var id=linkId(a);if(!id)return;"
            "var tile=a.closest('.workshopItem,.collectionItem,.workshopItemCollection,.workshopBrowseItem');"
            "if(!tile){if(!a.querySelector('img'))return;tile=a;}"
            "if(seen.has(tile))return;seen.add(tile);"
            "var status=map[id];var badge=tile.querySelector('.sts2-badge');"
            "if(!status){if(badge)badge.remove();tile.classList.remove('sts2-tile');return;}"
            "tile.classList.add('sts2-tile');"
            "if(!badge){badge=document.createElement('div');badge.className='sts2-badge';tile.appendChild(badge);}"
            "badge.textContent='\u2713 '+status;"
        "});"
        "var page;try{page=new URL(location.href).searchParams.get('id');}catch(e){}"
        "var title=document.querySelector('.workshopItemTitle');"
        "if(title&&page){var tag=title.querySelector('.sts2-title-badge');var status=map[page];"
            "if(!status){if(tag)tag.remove();}"
            "else{if(!tag){tag=document.createElement('span');tag.className='sts2-title-badge';title.appendChild(tag);}"
            "tag.textContent='\u2713 '+status+' in launcher';}}"
    "}"
    "var pending=false;"
    "function schedule(){if(pending)return;pending=true;requestAnimationFrame(function(){pending=false;relabel();});}"
    "window.__sts2SetInstalled=function(map){window.__sts2Installed=map||{};relabel();};"
    "document.addEventListener('click',function(e){"
        "var el=e.target&&e.target.closest?e.target.closest(selector):null;"
        "if(!el)return;var id=itemId(el);if(!id)return;"
        "e.preventDefault();e.stopImmediatePropagation();"
        "window.webkit.messageHandlers.sts2Workshop.postMessage(String(id));"
    "},true);"
    "relabel();"
    "new MutationObserver(function(records){"
        "for(var i=0;i<records.length;i++){var n=records[i].target;"
            "if(!(n.classList&&(n.classList.contains('sts2-badge')||n.classList.contains('sts2-title-badge')))){schedule();return;}}"
    "}).observe(document.documentElement,{childList:true,subtree:true});"
"})();";

static BOOL launcherSteamHost(NSString *host) {
    host=host.lowercaseString;
    for(NSString *domain in @[@"steamcommunity.com",@"steampowered.com",@"steamstatic.com",@"akamaihd.net",@"steamusercontent.com"])
        if([host isEqualToString:domain] || [host hasSuffix:[@"." stringByAppendingString:domain]]) return YES;
    return NO;
}

@interface LauncherWorkshopWeb : UIViewController<WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate>
@property(nonatomic,copy) dispatch_block_t close;
@property(nonatomic,copy) BOOL (^install)(NSString *itemId);
@property(nonatomic,copy) NSDictionary<NSString *,NSString *> *(^installedItems)(void);
- (void)refreshInstalled;
- (void)showStatus:(NSString *)message busy:(BOOL)busy;
@end

// WKUserContentController retains its handlers; break the cycle with a weak proxy.
@interface LauncherWorkshopScriptProxy : NSObject<WKScriptMessageHandler>
@property(nonatomic,weak) id<WKScriptMessageHandler> target;
@end
@implementation LauncherWorkshopScriptProxy
- (void)userContentController:(WKUserContentController *)controller didReceiveScriptMessage:(WKScriptMessage *)message {
    [self.target userContentController:controller didReceiveScriptMessage:message];
}
@end

@interface LauncherWorkshopWeb ()
@property(nonatomic,strong) WKWebView *web;
@property(nonatomic,strong) UILabel *statusLabel;
@property(nonatomic,strong) UIActivityIndicatorView *spinner;
@property(nonatomic,strong) UIButton *backButton,*forwardButton,*installButton;
@property(nonatomic,strong) UILabel *pageLabel;
@property(nonatomic,copy) NSDictionary<NSString *,NSString *> *installed;
@property(nonatomic,assign) BOOL wasBusy;
@end

@implementation LauncherWorkshopWeb
- (UIButton *)toolButton:(NSString *)symbol title:(NSString *)title action:(SEL)action {
    UIButtonConfiguration *style=UIButtonConfiguration.plainButtonConfiguration;
    if(symbol) style.image=[UIImage systemImageNamed:symbol];
    style.title=title;
    style.imagePadding=5;
    UIButton *button=[UIButton buttonWithConfiguration:style primaryAction:nil];
    [button addTarget:self action:action forControlEvents:UIControlEventTouchUpInside];
    if(!title) button.accessibilityLabel=symbol;
    return button;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor=UIColor.systemBackgroundColor;
    UIButton *close=[self toolButton:@"chevron.backward" title:@"Mods" action:@selector(closePressed)];
    UILabel *heading=[UILabel new];
    heading.text=@"Workshop";
    heading.font=[UIFont preferredFontForTextStyle:UIFontTextStyleHeadline];
    self.backButton=[self toolButton:@"arrow.backward" title:nil action:@selector(backPressed)];
    self.backButton.accessibilityLabel=@"Back";
    self.forwardButton=[self toolButton:@"arrow.forward" title:nil action:@selector(forwardPressed)];
    self.forwardButton.accessibilityLabel=@"Forward";
    UIButton *reload=[self toolButton:@"arrow.clockwise" title:nil action:@selector(reloadPressed)];
    reload.accessibilityLabel=@"Reload";
    UIButton *home=[self toolButton:@"house" title:nil action:@selector(homePressed)];
    home.accessibilityLabel=@"Workshop home";
    self.installButton=[self toolButton:@"square.and.arrow.down" title:@"Install this item" action:@selector(installPagePressed)];
    self.installButton.enabled=NO;
    self.spinner=[[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleMedium];
    self.spinner.hidesWhenStopped=YES;
    self.statusLabel=[UILabel new];
    self.statusLabel.font=[UIFont preferredFontForTextStyle:UIFontTextStyleFootnote];
    self.statusLabel.textColor=UIColor.secondaryLabelColor;
    self.statusLabel.numberOfLines=2;
    self.statusLabel.text=@"Tap Install in launcher on any item to download it for this profile.";
    [self.statusLabel setContentCompressionResistancePriority:UILayoutPriorityDefaultLow forAxis:UILayoutConstraintAxisHorizontal];

    UIStackView *bar=[[UIStackView alloc] initWithArrangedSubviews:@[close,heading,self.backButton,self.forwardButton,reload,home,
        self.spinner,self.statusLabel,self.installButton]];
    bar.alignment=UIStackViewAlignmentCenter;
    bar.spacing=6;
    [bar setCustomSpacing:14 afterView:heading];

    WKWebViewConfiguration *configuration=[WKWebViewConfiguration new];
    configuration.websiteDataStore=WKWebsiteDataStore.defaultDataStore; // Keeps the Steam login between visits.
    LauncherWorkshopScriptProxy *proxy=[LauncherWorkshopScriptProxy new];
    proxy.target=self;
    [configuration.userContentController addScriptMessageHandler:proxy name:@"sts2Workshop"];
    [configuration.userContentController addUserScript:[[WKUserScript alloc] initWithSource:LauncherWorkshopScript
        injectionTime:WKUserScriptInjectionTimeAtDocumentEnd forMainFrameOnly:NO]];
    self.web=[[WKWebView alloc] initWithFrame:CGRectZero configuration:configuration];
    self.web.navigationDelegate=self;
    self.web.UIDelegate=self;
    self.web.allowsBackForwardNavigationGestures=YES;
    [self.web addObserver:self forKeyPath:@"URL" options:0 context:nil];
    [self.web addObserver:self forKeyPath:@"loading" options:0 context:nil];

    self.pageLabel=[UILabel new];
    self.pageLabel.font=[UIFont preferredFontForTextStyle:UIFontTextStyleSubheadline];
    self.pageLabel.adjustsFontForContentSizeCategory=YES;
    self.pageLabel.hidden=YES;
    UIStackView *screen=[[UIStackView alloc] initWithArrangedSubviews:@[bar,self.pageLabel,self.web]];
    screen.axis=UILayoutConstraintAxisVertical;
    screen.spacing=6;
    screen.translatesAutoresizingMaskIntoConstraints=NO;
    [self.view addSubview:screen];
    UILayoutGuide *safe=self.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [screen.topAnchor constraintEqualToAnchor:safe.topAnchor constant:6],
        [screen.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:10],
        [screen.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-10],
        [screen.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ]];
    [self homePressed];
}

- (void)dealloc {
    [self.web removeObserver:self forKeyPath:@"URL"];
    [self.web removeObserver:self forKeyPath:@"loading"];
    [self.web.configuration.userContentController removeScriptMessageHandlerForName:@"sts2Workshop"];
}

- (void)observeValueForKeyPath:(NSString *)keyPath ofObject:(id)object change:(NSDictionary *)change context:(void *)context {
    self.backButton.enabled=self.web.canGoBack;
    self.forwardButton.enabled=self.web.canGoForward;
    self.installButton.enabled=[self pageItemId]!=nil;
    [self updatePageLabel];
    if([keyPath isEqualToString:@"loading"] && !self.web.loading && !self.statusBusy) [self.spinner stopAnimating];
}

- (NSString *)pageItemId {
    NSURLComponents *components=[NSURLComponents componentsWithURL:self.web.URL resolvingAgainstBaseURL:NO];
    if(!launcherSteamHost(components.host ?: @"") || ![components.path containsString:@"/sharedfiles/filedetails"]) return nil;
    for(NSURLQueryItem *item in components.queryItems)
        if([item.name isEqualToString:@"id"] && item.value.length && [item.value rangeOfCharacterFromSet:
            NSCharacterSet.decimalDigitCharacterSet.invertedSet].location==NSNotFound) return item.value;
    return nil;
}

// The installed state for the page in view, outside the web content.
- (void)updatePageLabel {
    NSString *item=[self pageItemId];
    NSString *status=item?self.installed[item]:nil;
    self.pageLabel.hidden=item==nil;
    if(!item)return;
    if(status){
        self.pageLabel.text=[NSString stringWithFormat:@"\u2713 %@ in this launch profile",status];
        self.pageLabel.textColor=UIColor.systemGreenColor;
    }else{
        self.pageLabel.text=@"Not installed in this launch profile";
        self.pageLabel.textColor=UIColor.secondaryLabelColor;
    }
    NSString *title=self.installed[item]?@"Reinstall this item":@"Install this item";
    UIButtonConfiguration *style=self.installButton.configuration;
    if(![style.title isEqualToString:title]){style.title=title;self.installButton.configuration=style;}
}

- (void)refreshInstalled {
    self.installed=self.installedItems?self.installedItems():@{};
    [self updatePageLabel];
    NSData *json=[NSJSONSerialization dataWithJSONObject:self.installed ?: @{} options:0 error:nil];
    NSString *map=json?[[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]:@"{}";
    NSString *script=[NSString stringWithFormat:@"window.__sts2SetInstalled&&window.__sts2SetInstalled(%@)",map];
    [self.web evaluateJavaScript:script completionHandler:nil];
}

- (void)webView:(WKWebView *)webView didFinishNavigation:(WKNavigation *)navigation { [self refreshInstalled]; }

- (BOOL)statusBusy { return self.spinner.isAnimating && self.statusLabel.tag==1; }

- (void)showStatus:(NSString *)message busy:(BOOL)busy {
    if(message.length) self.statusLabel.text=message;
    self.statusLabel.tag=busy?1:0;
    // An install or removal just finished: update the badges.
    if(self.wasBusy && !busy) [self refreshInstalled];
    self.wasBusy=busy;
    if(busy)[self.spinner startAnimating];
    else if(!self.web.loading)[self.spinner stopAnimating];
}

- (void)requestInstall:(NSString *)itemId {
    if(itemId.length==0 || itemId.length>20 || [itemId rangeOfCharacterFromSet:
        NSCharacterSet.decimalDigitCharacterSet.invertedSet].location!=NSNotFound) return;
    if(self.install && self.install(itemId)) [self showStatus:@"Reading Workshop item…" busy:YES];
}

- (void)userContentController:(WKUserContentController *)controller didReceiveScriptMessage:(WKScriptMessage *)message {
    if(![message.name isEqualToString:@"sts2Workshop"] || ![message.body isKindOfClass:NSString.class]) return;
    if(!launcherSteamHost(message.frameInfo.securityOrigin.host ?: @"")) return;
    [self requestInstall:message.body];
}

// Steam pages stay in the pane; other links, such as mod authors' sites, open in Safari.
- (void)webView:(WKWebView *)webView decidePolicyForNavigationAction:(WKNavigationAction *)action
    decisionHandler:(void (^)(WKNavigationActionPolicy))decisionHandler {
    NSURL *url=action.request.URL;
    BOOL web=[url.scheme isEqualToString:@"https"] || [url.scheme isEqualToString:@"http"];
    if(!action.targetFrame.isMainFrame && action.targetFrame){ decisionHandler(WKNavigationActionPolicyAllow); return; }
    if(web && launcherSteamHost(url.host ?: @"")){ decisionHandler(WKNavigationActionPolicyAllow); return; }
    if([url.scheme isEqualToString:@"about"]){ decisionHandler(WKNavigationActionPolicyAllow); return; }
    decisionHandler(WKNavigationActionPolicyCancel);
    if(web || [url.scheme isEqualToString:@"mailto"]) [UIApplication.sharedApplication openURL:url options:@{} completionHandler:nil];
}

// Links that ask for a new window open in the same pane.
- (WKWebView *)webView:(WKWebView *)webView createWebViewWithConfiguration:(WKWebViewConfiguration *)configuration
    forNavigationAction:(WKNavigationAction *)action windowFeatures:(WKWindowFeatures *)features {
    if(action.request.URL) [webView loadRequest:action.request];
    return nil;
}

- (void)webView:(WKWebView *)webView didStartProvisionalNavigation:(WKNavigation *)navigation { [self.spinner startAnimating]; }
- (void)webView:(WKWebView *)webView didFailProvisionalNavigation:(WKNavigation *)navigation withError:(NSError *)error {
    if(error.code!=NSURLErrorCancelled) [self showStatus:@"Steam Community could not be loaded. Check the connection and reload." busy:NO];
}

- (void)closePressed { if(self.close) self.close(); }
- (void)backPressed { [self.web goBack]; }
- (void)forwardPressed { [self.web goForward]; }
- (void)reloadPressed { [self.web reload]; }
- (void)homePressed { [self.web loadRequest:[NSURLRequest requestWithURL:[NSURL URLWithString:LauncherWorkshopHome]]]; }
- (void)installPagePressed { [self requestInstall:[self pageItemId]]; }
@end
