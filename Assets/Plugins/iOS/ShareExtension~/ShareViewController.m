// XR Wall Art share extension.
//
// Puts the app in the iOS Share menu. When the user shares a picture (from Photos, Safari,
// Pinterest, Files...) this extension:
//   1. gets the picture - directly, or by downloading it when only a link was shared
//      (for a web page it uses the page's preview picture, e.g. the pin on a Pinterest page),
//   2. turns it upright, shrinks it and saves it as a JPEG in the App Group folder that the
//      extension and the app share,
//   3. opens the app (xrwallart://shared), which picks the picture up and goes straight to the
//      camera with it ready to hang.
//
// This file is NOT part of the Unity plugin: the folder name ends in "~", so Unity ignores it.
// Assets/Editor/IOSSharePostBuild.cs copies it into the exported Xcode project and creates the
// extension target. The app side is in Assets/Plugins/iOS/WallArtNative.mm (share inbox) and
// Assets/Scripts/SharedImageInbox.cs.

#import <UIKit/UIKit.h>
#import <ImageIO/ImageIO.h>

static NSString* const kTypeImage = @"public.image";
static NSString* const kTypeURL = @"public.url";
static const CGFloat kMaxPixelSize = 1600;                    // same limit as the in-app photo picker
static const NSUInteger kMaxDownloadBytes = 40 * 1024 * 1024;
static const NSUInteger kMaxHTMLBytes = 1024 * 1024;

@interface ShareViewController : UIViewController
@end

@implementation ShareViewController
{
    UILabel* _label;
    UIActivityIndicatorView* _spinner;
    BOOL _started;
    BOOL _finished;
}

// ---------------------------------------------------------------- view

- (void)viewDidLoad
{
    [super viewDidLoad];
    self.view.backgroundColor = [UIColor systemBackgroundColor];

    _spinner = [[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleLarge];
    _spinner.translatesAutoresizingMaskIntoConstraints = NO;
    [_spinner startAnimating];

    _label = [[UILabel alloc] init];
    _label.translatesAutoresizingMaskIntoConstraints = NO;
    _label.text = @"Sending to XR Wall Art…";
    _label.font = [UIFont preferredFontForTextStyle:UIFontTextStyleHeadline];
    _label.textColor = [UIColor labelColor];
    _label.textAlignment = NSTextAlignmentCenter;
    _label.numberOfLines = 0;

    UIStackView* stack = [[UIStackView alloc] initWithArrangedSubviews:@[_spinner, _label]];
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    stack.axis = UILayoutConstraintAxisVertical;
    stack.alignment = UIStackViewAlignmentCenter;
    stack.spacing = 18;
    [self.view addSubview:stack];

    [NSLayoutConstraint activateConstraints:@[
        [stack.centerXAnchor constraintEqualToAnchor:self.view.centerXAnchor],
        [stack.centerYAnchor constraintEqualToAnchor:self.view.centerYAnchor],
        [stack.leadingAnchor constraintGreaterThanOrEqualToAnchor:self.view.leadingAnchor constant:32],
        [stack.trailingAnchor constraintLessThanOrEqualToAnchor:self.view.trailingAnchor constant:-32]
    ]];
}

- (void)viewDidAppear:(BOOL)animated
{
    [super viewDidAppear:animated];
    if (_started) return;
    _started = YES;
    [self start];
}

// ---------------------------------------------------------------- finding the picture

- (void)start
{
    NSItemProvider* imageProvider = nil;
    NSItemProvider* urlProvider = nil;

    for (NSExtensionItem* item in self.extensionContext.inputItems)
    {
        for (NSItemProvider* provider in item.attachments)
        {
            if (imageProvider == nil && [provider hasItemConformingToTypeIdentifier:kTypeImage])
                imageProvider = provider;
            else if (urlProvider == nil && [provider hasItemConformingToTypeIdentifier:kTypeURL])
                urlProvider = provider;
        }
    }

    if (imageProvider != nil) [self loadImageFromProvider:imageProvider fallback:urlProvider];
    else if (urlProvider != nil) [self loadURLFromProvider:urlProvider];
    else [self failWithMessage:@"XR Wall Art can only open pictures."];
}

- (void)loadImageFromProvider:(NSItemProvider*)provider fallback:(NSItemProvider*)urlProvider
{
    [provider loadDataRepresentationForTypeIdentifier:kTypeImage completionHandler:^(NSData* data, NSError* error) {
        NSData* jpeg = data != nil ? [self normalizedJPEGFromData:data] : nil;
        if (jpeg != nil)
        {
            [self deliver:jpeg];
            return;
        }

        // Some apps only hand over a UIImage object (e.g. an edited screenshot)
        if ([provider canLoadObjectOfClass:[UIImage class]])
        {
            [provider loadObjectOfClass:[UIImage class] completionHandler:^(id<NSItemProviderReading> object, NSError* objectError) {
                UIImage* image = [(NSObject*)object isKindOfClass:[UIImage class]] ? (UIImage*)object : nil;
                NSData* encoded = image != nil ? UIImageJPEGRepresentation(image, 0.95) : nil;
                NSData* result = encoded != nil ? [self normalizedJPEGFromData:encoded] : nil;
                if (result != nil) [self deliver:result];
                else if (urlProvider != nil) [self loadURLFromProvider:urlProvider];
                else [self failWithMessage:@"That picture could not be opened."];
            }];
        }
        else if (urlProvider != nil)
        {
            [self loadURLFromProvider:urlProvider];
        }
        else
        {
            [self failWithMessage:@"That picture could not be opened."];
        }
    }];
}

- (void)loadURLFromProvider:(NSItemProvider*)provider
{
    [provider loadItemForTypeIdentifier:kTypeURL options:nil completionHandler:^(id<NSSecureCoding> item, NSError* error) {
        NSURL* url = nil;
        if ([(NSObject*)item isKindOfClass:[NSURL class]]) url = (NSURL*)item;
        else if ([(NSObject*)item isKindOfClass:[NSString class]]) url = [NSURL URLWithString:(NSString*)item];

        if (url == nil)
        {
            [self failWithMessage:@"XR Wall Art can only open pictures."];
            return;
        }

        if (url.isFileURL)
        {
            NSData* data = [NSData dataWithContentsOfURL:url options:NSDataReadingMappedIfSafe error:nil];
            NSData* jpeg = data != nil ? [self normalizedJPEGFromData:data] : nil;
            if (jpeg != nil) [self deliver:jpeg];
            else [self failWithMessage:@"That file is not a picture."];
            return;
        }

        NSString* scheme = url.scheme.lowercaseString;
        if (![scheme isEqualToString:@"https"] && ![scheme isEqualToString:@"http"])
        {
            [self failWithMessage:@"XR Wall Art can only open pictures."];
            return;
        }
        [self downloadImageFromURL:url allowPage:YES];
    }];
}

// Downloads a picture. If the link turns out to be a web page, looks for the page's preview
// picture (the one shown when the link is shared in a chat) and downloads that instead.
- (void)downloadImageFromURL:(NSURL*)url allowPage:(BOOL)allowPage
{
    NSMutableURLRequest* request = [NSMutableURLRequest requestWithURL:url
                                                           cachePolicy:NSURLRequestUseProtocolCachePolicy
                                                       timeoutInterval:15];
    // Many sites only send their preview tags to browsers
    [request setValue:@"Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1"
   forHTTPHeaderField:@"User-Agent"];

    NSURLSessionDataTask* task = [[NSURLSession sharedSession] dataTaskWithRequest:request
                                                                 completionHandler:^(NSData* data, NSURLResponse* response, NSError* error) {
        if (data.length == 0 || data.length > kMaxDownloadBytes)
        {
            [self failWithMessage:@"The picture could not be downloaded. Check your connection and try again."];
            return;
        }

        NSData* jpeg = [self normalizedJPEGFromData:data];
        if (jpeg != nil)
        {
            [self deliver:jpeg];
            return;
        }

        NSURL* previewURL = allowPage ? [self previewImageURLInHTML:data baseURL:(response.URL ?: url)] : nil;
        if (previewURL != nil) [self downloadImageFromURL:previewURL allowPage:NO];
        else [self failWithMessage:@"No picture was found there. Try sharing the picture itself."];
    }];
    [task resume];
}

// Finds <meta property="og:image" content="..."> (or the Twitter equivalent) in a page.
- (NSURL*)previewImageURLInHTML:(NSData*)data baseURL:(NSURL*)baseURL
{
    NSData* head = data.length > kMaxHTMLBytes ? [data subdataWithRange:NSMakeRange(0, kMaxHTMLBytes)] : data;
    NSString* html = [[NSString alloc] initWithData:head encoding:NSUTF8StringEncoding];
    if (html == nil) html = [[NSString alloc] initWithData:head encoding:NSISOLatin1StringEncoding];
    if (html == nil) return nil;

    NSRegularExpression* tagPattern = [NSRegularExpression regularExpressionWithPattern:@"<meta\\b[^>]*>"
                                                                                options:NSRegularExpressionCaseInsensitive
                                                                                  error:nil];
    NSRegularExpression* namePattern = [NSRegularExpression regularExpressionWithPattern:@"(?:property|name)\\s*=\\s*[\"'](og:image(?::secure_url|:url)?|twitter:image(?::src)?)[\"']"
                                                                                 options:NSRegularExpressionCaseInsensitive
                                                                                   error:nil];
    NSRegularExpression* contentPattern = [NSRegularExpression regularExpressionWithPattern:@"content\\s*=\\s*[\"']([^\"']+)[\"']"
                                                                                    options:NSRegularExpressionCaseInsensitive
                                                                                      error:nil];

    for (NSTextCheckingResult* match in [tagPattern matchesInString:html options:0 range:NSMakeRange(0, html.length)])
    {
        NSString* tag = [html substringWithRange:match.range];
        NSRange whole = NSMakeRange(0, tag.length);
        if ([namePattern firstMatchInString:tag options:0 range:whole] == nil) continue;

        NSTextCheckingResult* content = [contentPattern firstMatchInString:tag options:0 range:whole];
        if (content == nil || content.numberOfRanges < 2) continue;

        NSString* value = [tag substringWithRange:[content rangeAtIndex:1]];
        value = [value stringByReplacingOccurrencesOfString:@"&amp;" withString:@"&"];
        value = [value stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
        if (value.length == 0) continue;

        NSURL* resolved = [[NSURL URLWithString:value relativeToURL:baseURL] absoluteURL];
        NSString* scheme = resolved.scheme.lowercaseString;
        if (resolved != nil && ([scheme isEqualToString:@"https"] || [scheme isEqualToString:@"http"]))
            return resolved;
    }
    return nil;
}

// ---------------------------------------------------------------- preparing the picture

// Decodes any image format iOS knows, applies the EXIF rotation, limits the size and flattens
// transparency onto white. Returns nil if the data is not an image. ImageIO decodes straight to
// the small size, so even a 48 MP photo stays within a share extension's memory limit.
- (NSData*)normalizedJPEGFromData:(NSData*)data
{
    CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)data, NULL);
    if (source == NULL) return nil;

    NSDictionary* options = @{
        (id)kCGImageSourceCreateThumbnailFromImageAlways: @YES,
        (id)kCGImageSourceCreateThumbnailWithTransform: @YES,
        (id)kCGImageSourceThumbnailMaxPixelSize: @(kMaxPixelSize),
        (id)kCGImageSourceShouldCacheImmediately: @YES
    };
    CGImageRef scaled = CGImageSourceCreateThumbnailAtIndex(source, 0, (__bridge CFDictionaryRef)options);
    CFRelease(source);
    if (scaled == NULL) return nil;

    CGSize size = CGSizeMake(CGImageGetWidth(scaled), CGImageGetHeight(scaled));
    if (size.width < 8 || size.height < 8)
    {
        CGImageRelease(scaled);
        return nil;
    }

    UIGraphicsImageRendererFormat* format = [UIGraphicsImageRendererFormat preferredFormat];
    format.scale = 1;
    format.opaque = YES;
    UIGraphicsImageRenderer* renderer = [[UIGraphicsImageRenderer alloc] initWithSize:size format:format];
    UIImage* picture = [UIImage imageWithCGImage:scaled];
    UIImage* flattened = [renderer imageWithActions:^(UIGraphicsImageRendererContext* context) {
        [[UIColor whiteColor] setFill];
        [context fillRect:CGRectMake(0, 0, size.width, size.height)];
        [picture drawInRect:CGRectMake(0, 0, size.width, size.height)];
    }];
    CGImageRelease(scaled);

    return UIImageJPEGRepresentation(flattened, 0.9);
}

// ---------------------------------------------------------------- handing over to the app

- (void)deliver:(NSData*)jpeg
{
    NSString* group = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"WallArtAppGroup"];
    NSURL* container = group.length > 0
        ? [[NSFileManager defaultManager] containerURLForSecurityApplicationGroupIdentifier:group]
        : nil;
    if (container == nil)
    {
        [self failWithMessage:@"XR Wall Art is not set up to receive pictures (the App Group is missing from this build)."];
        return;
    }

    NSURL* inbox = [container URLByAppendingPathComponent:@"SharedImages" isDirectory:YES];
    [[NSFileManager defaultManager] createDirectoryAtURL:inbox withIntermediateDirectories:YES attributes:nil error:nil];

    // The timestamp keeps pictures in the order they were shared
    long long milliseconds = (long long)([[NSDate date] timeIntervalSince1970] * 1000.0);
    NSString* unique = [[[NSUUID UUID] UUIDString] substringToIndex:8];
    NSString* name = [NSString stringWithFormat:@"shared_%013lld_%@.jpg", milliseconds, unique];

    if (![jpeg writeToURL:[inbox URLByAppendingPathComponent:name] atomically:YES])
    {
        [self failWithMessage:@"The picture could not be saved."];
        return;
    }

    dispatch_async(dispatch_get_main_queue(), ^{
        [self openHostApp];
    });
}

// Extensions may not use UIApplication directly, but the application object is still at the end
// of the responder chain and can be asked to open our own app's URL. If a future iOS version
// stops allowing this, the picture is not lost: it waits in the inbox and the app picks it up the
// next time it is opened, which is what the message below tells the user.
- (void)openHostApp
{
    NSString* scheme = [[NSBundle mainBundle] objectForInfoDictionaryKey:@"WallArtURLScheme"];
    NSURL* url = scheme.length > 0 ? [NSURL URLWithString:[scheme stringByAppendingString:@"://shared"]] : nil;
    SEL openSelector = NSSelectorFromString(@"openURL:options:completionHandler:");

    BOOL asked = NO;
    if (url != nil)
    {
        for (UIResponder* responder = self; responder != nil; responder = responder.nextResponder)
        {
            if (![responder isKindOfClass:[UIApplication class]] || ![responder respondsToSelector:openSelector]) continue;

            NSDictionary* openOptions = @{};
            void (^completion)(BOOL) = ^(BOOL opened) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    if (opened) [self finish];
                    else [self showSavedForLater];
                });
            };

            NSInvocation* invocation = [NSInvocation invocationWithMethodSignature:[responder methodSignatureForSelector:openSelector]];
            invocation.target = responder;
            invocation.selector = openSelector;
            [invocation setArgument:&url atIndex:2];
            [invocation setArgument:&openOptions atIndex:3];
            [invocation setArgument:&completion atIndex:4];
            [invocation retainArguments];
            [invocation invoke];
            asked = YES;
            break;
        }
    }

    if (!asked)
    {
        [self showSavedForLater];
        return;
    }

    // In case iOS never calls back
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(2.0 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        [self showSavedForLater];
    });
}

- (void)showSavedForLater
{
    if (_finished) return;
    [_spinner stopAnimating];
    _label.text = @"Picture sent.\nOpen XR Wall Art to hang it.";
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(1.8 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        [self finish];
    });
}

- (void)finish
{
    if (_finished) return;
    _finished = YES;
    [self.extensionContext completeRequestReturningItems:@[] completionHandler:nil];
}

- (void)failWithMessage:(NSString*)message
{
    dispatch_async(dispatch_get_main_queue(), ^{
        if (self->_finished) return;
        [self->_spinner stopAnimating];
        self->_label.text = @"";

        UIAlertController* alert = [UIAlertController alertControllerWithTitle:@"XR Wall Art"
                                                                       message:message
                                                                preferredStyle:UIAlertControllerStyleAlert];
        [alert addAction:[UIAlertAction actionWithTitle:@"OK" style:UIAlertActionStyleDefault handler:^(UIAlertAction* action) {
            if (self->_finished) return;
            self->_finished = YES;
            NSError* error = [NSError errorWithDomain:NSCocoaErrorDomain code:NSUserCancelledError userInfo:nil];
            [self.extensionContext cancelRequestWithError:error];
        }]];
        [self presentViewController:alert animated:YES completion:nil];
    });
}

@end
