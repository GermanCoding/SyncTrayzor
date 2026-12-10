#nullable enable
using Stylet;
using SyncTrayzor.Syncthing;
using SyncTrayzor.Utils;
using System;
using System.Globalization;
using CefSharp;
using CefSharp.Wpf;
using SyncTrayzor.Services.Config;
using System.IO;
using System.Threading;
using System.Windows;
using SyncTrayzor.Services;
using SyncTrayzor.Properties;
using Microsoft.WindowsAPICodePack.Dialogs;
using CefSharp.Handler;
using SyncTrayzor.Localization;

namespace SyncTrayzor.Pages
{
    public class ViewerViewModel : Screen, IResourceRequestHandlerFactory, ILifeSpanHandler, IContextMenuHandler,
        IDisposable
    {
        private const int ErrorSharingViolation = unchecked((int)0x80070020);

        private readonly IWindowManager windowManager;
        private readonly ISyncthingManager syncthingManager;
        private readonly IProcessStartProvider processStartProvider;
        private readonly IConfigurationProvider configurationProvider;
        private readonly IApplicationPathsProvider pathsProvider;

        private readonly CustomResourceRequestHandler customResourceRequestHandler;

        private readonly object cultureLock = new(); // This can be read from many threads
        private readonly Lock _initLock = new();
        private CultureInfo? culture;
        private double zoomLevel;

        public string? Location
        {
            get => WebBrowser?.Address;
            private set
            {
                if (WebBrowser != null)
                    WebBrowser.Address = value;
            }
        }

        private SyncthingState syncthingState { get; set; }
        public bool ShowSyncthingStarting => syncthingState == SyncthingState.Starting;
        public bool ShowSyncthingStopped => syncthingState == SyncthingState.Stopped;

        public ChromiumWebBrowser? WebBrowser { get; set; }

        private JavascriptCallbackObject callback;

        public ViewerViewModel(
            IWindowManager windowManager,
            ISyncthingManager syncthingManager,
            IConfigurationProvider configurationProvider,
            IProcessStartProvider processStartProvider,
            IApplicationPathsProvider pathsProvider)
        {
            this.windowManager = windowManager;
            this.syncthingManager = syncthingManager;
            this.processStartProvider = processStartProvider;
            this.configurationProvider = configurationProvider;
            this.pathsProvider = pathsProvider;

            var configuration = this.configurationProvider.Load();
            zoomLevel = configuration.SyncthingWebBrowserZoomLevel;

            this.syncthingManager.StateChanged += SyncthingStateChanged;

            customResourceRequestHandler = new CustomResourceRequestHandler(this);
            callback = new JavascriptCallbackObject(this);

            SetCulture(configuration);
            configurationProvider.ConfigurationChanged += ConfigurationChanged;
        }

        private void SyncthingStateChanged(object? sender, SyncthingStateChangedEventArgs e)
        {
            syncthingState = e.NewState;
            RefreshBrowser();
        }

        private void ConfigurationChanged(object? sender, ConfigurationChangedEventArgs e)
        {
            SetCulture(e.NewConfiguration);
        }

        private void SetCulture(Configuration configuration)
        {
            lock (cultureLock)
            {
                culture = configuration.UseComputerCulture
                    ? CultureInfo.CurrentUICulture
                    : CultureInfo.GetCultureInfoByIetfLanguageTag("en-US");
            }
        }

        protected override void OnInitialActivate()
        {
            if (!(Cef.IsInitialized ?? false))
            {
                var configuration = configurationProvider.Load();

                string language;
                lock (cultureLock)
                {
                    language = culture!.Name;
                }

                lock (_initLock)
                {
                    // It may happen that we have another SyncTrazyor instance using the same CEF cache path
                    // This will cause a generic CEF initialization failure. Try to catch this early
                    // by acquiring the log file.
                    var cefCachePath = pathsProvider.CefCachePath;
                    var cefLock = cefCachePath + @"\lockfile";
                    try
                    {
                        using var lockFile = new FileStream(cefLock, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                            FileShare.None);
                    }
                    catch (IOException e) when (e.HResult == ErrorSharingViolation)
                    {
                        var msg = Localizer.Translate("ViewerView_CefCacheLocked", cefCachePath);
                        var title = Localizer.Translate("ViewerView_CefCacheLocked_Title");
                        windowManager.ShowMessageBox(msg, title, MessageBoxButton.OK, MessageBoxImage.Error);
                        Environment.Exit(1);
                    }
                    catch (Exception)
                    {
                        // Ignore potentially unrelated errors
                    }

                    var cefLogFile = pathsProvider.LogFilePath + @"\cef.log";
                    var settings = new CefSettings()
                    {
                        RemoteDebuggingPort = AppSettings.Instance.CefRemoteDebuggingPort,
                        // We really only want to set the LocalStorage path, but we don't have that level of control....
                        CachePath = cefCachePath,
                        LogFile = cefLogFile,
                        IgnoreCertificateErrors = true,
                        LogSeverity = LogSeverity.Warning,
                        AcceptLanguageList = language,
                        Locale = language
                    };

                    // CEF will attempt de-elevating the process when launched as admin. This is done by relaunching
                    // the current process in unprivileged mode. However, we're not equipped to handle such a
                    // process restart cleanly, so ask CEF to not relaunch. Running as admin is not ideal for security,
                    // but the user wants it...
                    settings.CefCommandLineArgs.Add("do-not-de-elevate");

                    // System proxy settings (which also specify a proxy for localhost) shouldn't affect us
                    settings.CefCommandLineArgs.Add("no-proxy-server", "1");
                    settings.CefCommandLineArgs.Add("disable-cache", "1");
                    settings.CefCommandLineArgs.Add("disable-extensions", "1");

                    if (configuration.DisableHardwareRendering)
                    {
                        settings.CefCommandLineArgs.Add("disable-gpu");
                        settings.CefCommandLineArgs.Add("disable-gpu-vsync");
                        try
                        {
                            settings.CefCommandLineArgs.Add("disable-gpu-compositing");
                        }
                        catch (ArgumentException)
                        {
                            // CefSharp 139+ may set this by default, ignore if unable to set the flag.
                        }

                        settings.CefCommandLineArgs.Add("disable-application-cache");
                    }

                    try
                    {
                        if (!Cef.Initialize(settings))
                        {
                            throw new InvalidOperationException("Unable to initialize CEF.");
                        }
                    }
                    catch (InvalidOperationException e)
                    {
                        throw new AggregateException(
                            $"SyncTrayzor was unable to initialize its embedded browser.\nWhen reporting this issue, please attach the CEF logfile @ \n{cefLogFile}\n in addition to this message and the normal SyncTrayzor logfile.",
                            e);
                    }
                }
            }

            var webBrowser = new ChromiumWebBrowser();
            InitializeBrowser(webBrowser);
            WebBrowser = webBrowser;
            RefreshBrowser();
        }

        private void InitializeBrowser(ChromiumWebBrowser webBrowser)
        {
            webBrowser.RequestHandler = new CustomRequestHandler();
            webBrowser.ResourceRequestHandlerFactory = this;
            webBrowser.LifeSpanHandler = this;
            webBrowser.MenuHandler = this;
            webBrowser.JavascriptObjectRepository.Settings.LegacyBindingEnabled = true;
            webBrowser.JavascriptObjectRepository.Register("callbackObject", callback);

            // So. Fun story. From https://github.com/cefsharp/CefSharp/issues/738#issuecomment-91099199, we need to set the zoom level
            // in the FrameLoadStart event. However, the IWpfWebBrowser's ZoomLevel is a DependencyProperty, and it wraps
            // the SetZoomLevel method on the unmanaged browser (which is exposed directly by ChromiumWebBrowser, but not by IWpfWebBrowser).
            // Now, FrameLoadState and FrameLoadEnd are called on a background thread, and since ZoomLevel is a DP, it can only be changed
            // from the UI thread (it's "helpful" and does a dispatcher check for us). But, if we dispatch back to the UI thread to call
            // ZoomLevel = xxx, then CEF seems to hit threading issues, and can sometimes render things entirely badly (massive icons, no
            // localization, bad spacing, no JavaScript at all, etc).
            // So, in this case, we need to call SetZoomLevel directly, as we can do that from the thread on which FrameLoadStart is called,
            // and everything's happy.
            // However, this means that the DP value isn't updated... Which means we can't use the DP at all. We have to call SetZoomLevel
            // *everywhere*, and that means keeping a local field zoomLevel to track the current zoom level. Such is life
            webBrowser.FrameLoadStart += (o, e) => webBrowser.SetZoomLevel(zoomLevel);
            webBrowser.FrameLoadEnd += (o, e) =>
            {
                if (e.Frame.IsMain && e.Url != "about:blank")
                {
                    // I tried to do this using Syncthing's events, but it's very painful - the DOM is updated some time
                    // after the event is fired. It's a lot easier to just watch for changes on the DOM.

                    var mutationObserverScript = $$"""
                        const addOpenFolderSelector = '#folders-0 .panel-footer .pull-right';
                        const addOpenFolderCallback = (node) => {
                            // remove any existing buttons, in case this is called multiple times
                            node.querySelectorAll('.synctrayzor-add-folder-button').forEach(n => n.remove());
                            
                            // create the button and add it to the node
                            const button = document.createElement('button');
                            button.className = 'btn btn-sm btn-default synctrayzor-add-folder-button';
                            button.textContent = '{{Resources.ViewerView_OpenFolder}}';
                            button.addEventListener('click', function() {
                                callbackObject.openFolder(angular.element(this).scope().folder.id);
                            });
                            
                            const buttonIcon = document.createElement('span');
                            buttonIcon.className = 'fa fa-folder-open';
                            buttonIcon.style.marginRight = '3px';
                            button.prepend(buttonIcon);

                            node.prepend(button);
                        };

                        const addFolderBrowseSelector = '#folderPath:not(.synctrayzor-add-folder-browse-button)';
                        const addFolderBrowseCallback = (node) => {
                            // this function is only expected to be called once

                            // mark the node so we don't add the button multiple times
                            node.classList.add('synctrayzor-add-folder-browse-button');
                            
                            node.removeAttribute('list');

                            // create a wrapper div to hold the input and button
                            const wrapper = document.createElement('div');
                            wrapper.style.display = 'flex';
                            node.replaceWith(wrapper);
                            
                            // create the button and add it to the wrapper
                            const button = document.createElement('button');
                            button.id = 'folderPathBrowseButton';
                            button.className = 'btn btn-sm btn-default';
                            button.textContent = '{{Resources.ViewerView_BrowseToFolder}}';
                            button.style.flexGrow = '1';
                            button.style.marginLeft = '5px';
                            button.addEventListener('click', function() {
                                callbackObject.browseFolderPath();
                            });

                            // add an observer for readonly attribute changes on the folder path input
                            const readOnlyObserver = new MutationObserver(() => {
                                if (node.readOnly) {
                                    button.setAttribute('disabled', 'disabled');
                                } else {
                                    button.removeAttribute('disabled');
                                }
                            });
                            readOnlyObserver.observe(node, {
                                attributes: true,
                                attributeFilter: ['readonly']
                            });

                            // add the input and button to the wrapper
                            wrapper.append(node);
                            wrapper.append(button);

                            // remove the datalist
                            document.querySelectorAll('#directory-list').forEach(n => n.remove());

                        };

                        const nodeObserver = new MutationObserver(mutations => {
                           for (const mutation of mutations) {
                               for (const node of mutation.addedNodes) {
                                   if (node.nodeType !== Node.ELEMENT_NODE) {
                                       continue;
                                   }

                                   // add the open folder button if applicable
                                   if (node.matches(addOpenFolderSelector)) {
                                       addOpenFolderCallback(node);
                                   }
                                   node.querySelectorAll(addOpenFolderSelector).forEach(addOpenFolderCallback);

                                   // add the folder browse button if applicable
                                   if (node.matches(addFolderBrowseSelector)) {
                                       addFolderBrowseCallback(node);
                                   }
                                   node.querySelectorAll(addFolderBrowseSelector).forEach(addFolderBrowseCallback);
                               }
                           }
                        });
                        nodeObserver.observe(document.body, {
                            childList: true,
                            subtree: true
                        });
                    """;

                    webBrowser.ExecuteScriptAsyncWhenPageLoaded( mutationObserverScript );

                }
            };

            // Chinese IME workaround, copied from
            // https://github.com/cefsharp/CefSharp/commit/c7c90581da7ed3dda80fd8304a856462d133d9a7
            webBrowser.PreviewTextInput += (o, e) =>
            {
                var host = webBrowser.GetBrowser().GetHost();
                var keyEvent = new KeyEvent();
                foreach (var character in e.Text)
                {
                    keyEvent.WindowsKeyCode = character;
                    keyEvent.Type = KeyEventType.Char;
                    host.SendKeyEvent(keyEvent);
                }

                e.Handled = true;
            };
        }

        public void RefreshBrowserNukeCache()
        {
            if (Location == GetSyncthingAddress().ToString())
            {
                WebBrowser?.Reload(ignoreCache: true);
            }
            else if (syncthingManager.State == SyncthingState.Running)
            {
                Location = GetSyncthingAddress().ToString();
            }
        }

        public void RefreshBrowser()
        {
            Location = "about:blank";
            if (syncthingManager.State == SyncthingState.Running)
            {
                Location = GetSyncthingAddress().ToString();
            }
        }

        public void ZoomIn()
        {
            ZoomTo(zoomLevel + 0.2);
        }

        public void ZoomOut()
        {
            ZoomTo(zoomLevel - 0.2);
        }

        public void ZoomReset()
        {
            ZoomTo(0.0);
        }

        private void ZoomTo(double zoomLevel)
        {
            if (WebBrowser == null || syncthingState != SyncthingState.Running)
                return;

            this.zoomLevel = zoomLevel;
            WebBrowser.SetZoomLevel(zoomLevel);
            configurationProvider.AtomicLoadAndSave(c => c.SyncthingWebBrowserZoomLevel = zoomLevel);
        }

        private void OpenFolder(string folderId)
        {
            if (!syncthingManager.Folders.TryFetchById(folderId, out var folder))
                return;

            processStartProvider.ShowFolderInExplorer(folder.Path);
        }

        private void BrowseFolderPath()
        {
            Execute.OnUIThread(() =>
            {
                var dialog = new CommonOpenFileDialog()
                {
                    IsFolderPicker = true,
                };
                var result = dialog.ShowDialog();
                if (result == CommonFileDialogResult.Ok)
                {
                    var script =
                        @"$('#folderPath').val('" + dialog.FileName.Replace("\\", "\\\\").Replace("'", "\\'") + "');" +
                        @"$('#folderPath').change();";
                    WebBrowser.ExecuteScriptAsync(script);
                }
            });
        }

        protected override void OnClose()
        {
            WebBrowser?.Dispose();
            WebBrowser = null;

            // This is such a dirty, horrible, hacky thing to do...
            // So it turns out that doesn't like being shut down, then re-initialized, see http://www.magpcss.org/ceforum/viewtopic.php?f=6&t=10807&start=10
            // and others. However, if we wait a little while (presumably for the WebBrowser to die and all open connections to the subprocess
            // to close), then kill it in a very dirty way (by killing the process rather than calling Cef.Shutdown), it springs back to life
            // when Cef.Initialize is called again.
            // I'm not 100% it's not leaking something somewhere, but it seems to work, and saves 50MB of idle memory usage
            // However, I'm not comfortable enough with this to enable it permanently yet
            //await Task.Delay(5000);
            //CefSharpHelper.TerminateCefSharpProcess();
        }

        public async void Start()
        {
            await syncthingManager.StartWithErrorDialogAsync(windowManager);
        }

        private Uri GetSyncthingAddress()
        {
            // SyncthingManager will always request over HTTPS, whether Syncthing enforces this or not.
            // However in an attempt to avoid #201 we'll use HTTP if available, and if not Syncthing will redirect us.
            var uriBuilder = new UriBuilder(syncthingManager.Address.NormalizeZeroHost())
            {
                Scheme = "http"
            };
            return uriBuilder.Uri;
        }

        bool IResourceRequestHandlerFactory.HasHandlers => true;

        IResourceRequestHandler IResourceRequestHandlerFactory.GetResourceRequestHandler(IWebBrowser chromiumWebBrowser,
            IBrowser browser, IFrame frame, IRequest request, bool isNavigation, bool isDownload,
            string requestInitiator, ref bool disableDefaultHandling)
        {
            return customResourceRequestHandler;
        }

        private CefReturnValue OnBeforeResourceLoad(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IRequestCallback callback)
        {
            var uri = new Uri(request.Url);
            // We can get http requests just after changing Syncthing's address: after we've navigated to about:blank but before navigating to
            // the new address (Which we do when Syncthing hits the 'running' State).
            // Therefore only open external browsers if Syncthing is actually running
            if (syncthingManager.State == SyncthingState.Running && (uri.Scheme == "http" || uri.Scheme == "https") &&
                uri.Host != GetSyncthingAddress().Host)
            {
                processStartProvider.StartDetached(request.Url);
                return CefReturnValue.Cancel;
            }

            // See https://github.com/canton7/SyncTrayzor/issues/13
            // and https://github.com/cefsharp/CefSharp/issues/534#issuecomment-60694502
            var headers = request.Headers;
            headers["X-API-Key"] = syncthingManager.ApiKey;

            // I don't know why it adds these, even when we explicitly disable caching.
            headers.Remove("Cache-Control");
            headers.Remove("If-None-Match");
            headers.Remove("If-Modified-Since");

            request.Headers = headers;

            return CefReturnValue.Continue;
        }

        void ILifeSpanHandler.OnBeforeClose(IWebBrowser browserControl, IBrowser browser)
        {
        }

        bool ILifeSpanHandler.OnBeforePopup(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture,
            IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings,
            ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
        {
            processStartProvider.StartDetached(targetUrl);
            newBrowser = null;
            return true;
        }

        void ILifeSpanHandler.OnAfterCreated(IWebBrowser browserControl, IBrowser browser)
        {
        }

        bool ILifeSpanHandler.DoClose(IWebBrowser browserControl, IBrowser browser)
        {
            return false;
        }

        void IContextMenuHandler.OnBeforeContextMenu(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model)
        {
            // Clear the default menu, just leaving our custom one
            model.Clear();
        }

        bool IContextMenuHandler.OnContextMenuCommand(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, CefMenuCommand commandId, CefEventFlags eventFlags)
        {
            return false;
        }

        void IContextMenuHandler.OnContextMenuDismissed(IWebBrowser browserControl, IBrowser browser, IFrame frame)
        {
        }

        bool IContextMenuHandler.RunContextMenu(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback)
        {
            return false;
        }

        public void Dispose()
        {
            syncthingManager.StateChanged -= SyncthingStateChanged;
            configurationProvider.ConfigurationChanged -= ConfigurationChanged;
        }

        private class CustomRequestHandler : RequestHandler
        {
            protected override bool OnCertificateError(IWebBrowser chromiumWebBrowser, IBrowser browser,
                CefErrorCode errorCode, string requestUrl, ISslInfo sslInfo, IRequestCallback callback)
            {
                // We shouldn't hit this because IgnoreCertificateErrors is true, but we do
                callback.Continue(true);
                return true;
            }
        }

        private class CustomResourceRequestHandler : ResourceRequestHandler
        {
            private readonly ViewerViewModel parent;

            public CustomResourceRequestHandler(ViewerViewModel parent)
            {
                this.parent = parent;
            }

            protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser chromiumWebBrowser, IBrowser browser,
                IFrame frame, IRequest request, IRequestCallback callback)
            {
                return parent.OnBeforeResourceLoad(chromiumWebBrowser, browser, frame, request, callback);
            }
        }

        private class JavascriptCallbackObject
        {
            private readonly ViewerViewModel parent;

            public JavascriptCallbackObject(ViewerViewModel parent)
            {
                this.parent = parent;
            }

            public void OpenFolder(string folderId)
            {
                parent.OpenFolder(folderId);
            }

            public void BrowseFolderPath()
            {
                parent.BrowseFolderPath();
            }
        }
    }
}