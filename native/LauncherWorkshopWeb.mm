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
    "function relabel(){"
        "document.querySelectorAll(selector).forEach(function(el){"
            "if(el.dataset.sts2)return;el.dataset.sts2='1';"
            "var text=el.querySelector('.subscribeText')||el.querySelector('span');"
            "if(text)text.textContent='Install in launcher';"
            "el.title='Download this item into the STS2 Launcher';"
        "});"
    "}"
    "document.addEventListener('click',function(e){"
        "var el=e.target&&e.target.closest?e.target.closest(selector):null;"
        "if(!el)return;var id=itemId(el);if(!id)return;"
        "e.preventDefault();e.stopImmediatePropagation();"
        "window.webkit.messageHandlers.sts2Workshop.postMessage(String(id));"
    "},true);"
    "relabel();"
    "new MutationObserver(relabel).observe(document.documentElement,{childList:true,subtree:true});"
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

    UIStackView *screen=[[UIStackView alloc] initWithArrangedSubviews:@[bar,self.web]];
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

- (BOOL)statusBusy { return self.spinner.isAnimating && self.statusLabel.tag==1; }

- (void)showStatus:(NSString *)message busy:(BOOL)busy {
    if(message.length) self.statusLabel.text=message;
    self.statusLabel.tag=busy?1:0;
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
