using AllLive.Core.Helper;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.ApplicationModel.Core;
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;

namespace AllLive.UWP.Helper
{
    public sealed class WebViewDouyuSignRunner : IDouyuSignRunner
    {
        private readonly CoreDispatcher _dispatcher;
        private readonly object _initSync = new object();
        private readonly SemaphoreSlim _execSync = new SemaphoreSlim(1, 1);

        private bool _initialized;
        private Task _initializationTask;
        private WebView _webView;
        private Popup _hostPopup;
        private Grid _hostContainer;

        public WebViewDouyuSignRunner(CoreDispatcher dispatcher = null)
        {
            _dispatcher = dispatcher ?? CoreApplication.MainView?.Dispatcher ?? throw new InvalidOperationException("UI dispatcher is not available.");
        }

        public Task<string> GenerateSignAsync(string html, string rid)
        {
            html = html ?? string.Empty;
            rid = rid ?? string.Empty;
            return ExecuteInternalAsync(html, rid, retryOnFailure: true);
        }

        // CryptoJS.MD5 最小 shim：斗鱼签名脚本只用到 CryptoJS.MD5(x).toString()。
        // 自行实现的紧凑 MD5（已用标准向量验证），避免引入整套 CryptoJS。
        private const string Md5ShimScript = @"
var CryptoJS={MD5:function(input){return{toString:function(){return __md5hex(String(input));}};}};
function __md5hex(s){
 function rl(v,c){return (v<<c)|(v>>>(32-c));}
 function add(x,y){var l=(x&0xffff)+(y&0xffff);var m=(x>>16)+(y>>16)+(l>>16);return (m<<16)|(l&0xffff);}
 var K=[],S=[7,12,17,22,7,12,17,22,7,12,17,22,7,12,17,22,5,9,14,20,5,9,14,20,5,9,14,20,5,9,14,20,4,11,16,23,4,11,16,23,4,11,16,23,4,11,16,23,6,10,15,21,6,10,15,21,6,10,15,21,6,10,15,21];
 for(var i=0;i<64;i++)K[i]=Math.floor(Math.abs(Math.sin(i+1))*4294967296);
 var bytes=[];var utf=unescape(encodeURIComponent(s));
 for(i=0;i<utf.length;i++)bytes.push(utf.charCodeAt(i));
 var bitLen=bytes.length*8;bytes.push(0x80);
 while(bytes.length%64!==56)bytes.push(0);
 for(i=0;i<8;i++)bytes.push(Math.floor(bitLen/Math.pow(2,8*i))%256);
 var a0=0x67452301,b0=0xefcdab89|0,c0=0x98badcfe|0,d0=0x10325476;
 for(var off=0;off<bytes.length;off+=64){
  var M=[];for(i=0;i<16;i++)M[i]=bytes[off+i*4]|(bytes[off+i*4+1]<<8)|(bytes[off+i*4+2]<<16)|(bytes[off+i*4+3]<<24);
  var A=a0,B=b0,C=c0,D=d0;
  for(i=0;i<64;i++){var F,g;
   if(i<16){F=(B&C)|(~B&D);g=i;}
   else if(i<32){F=(D&B)|(~D&C);g=(5*i+1)%16;}
   else if(i<48){F=B^C^D;g=(3*i+5)%16;}
   else{F=C^(B|~D);g=(7*i)%16;}
   var tmp=D;D=C;C=B;
   B=add(B,rl(add(add(A,F),add(K[i],M[g])),S[i]));
   A=tmp;
  }
  a0=add(a0,A);b0=add(b0,B);c0=add(c0,C);d0=add(d0,D);
 }
 function hex(v){var out='';for(var i=0;i<4;i++){var b=(v>>(i*8))&0xff;out+=('0'+b.toString(16)).slice(-2);}return out;}
 return hex(a0)+hex(b0)+hex(c0)+hex(d0);
}
";

        private async Task<string> ExecuteInternalAsync(string html, string rid, bool retryOnFailure)
        {
            // 等签名队列最多 15 秒：此前无超时，队列被已放弃的取流任务占满时
            // 切房取流会无限等待，表现为一直转圈。
            if (!await _execSync.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false))
            {
                return "ERROR:签名队列等待超时";
            }
            var releasedForRetry = false;
            try
            {
                await EnsureInitializedAsync().ConfigureAwait(false);

                if (string.IsNullOrEmpty(html) || string.IsNullOrEmpty(rid))
                {
                    return "ERROR:签名脚本或房间号为空";
                }

                var did = DouyuSignHelper.DeviceId;
                var time = AllLive.Core.Helper.Utils.GetTimestamp().ToString();

                return await RunOnUiThreadAsync(async () =>
                {
                    // 不用 InvokeScriptAsync("eval", html)：UWP WebView 对 eval 大段
                    // 脚本会抛 0x80020101。改为 NavigateToString 把 MD5 shim +
                    // 斗鱼脚本 + 包装函数作为页面脚本注入，导航完成后再直接
                    // InvokeScriptAsync 调用包装函数，JS 异常在包装层捕获回传。
                    var safeScript = Regex.Replace(html, "</script", "<\\/script", RegexOptions.IgnoreCase);
                    var page = "<html><head><meta charset='utf-8'></head><body><script>"
                        + Md5ShimScript
                        + safeScript
                        + "\nfunction douyuSign(rid,did,tt){try{return String(ub98484234(rid,did,tt));}catch(e){return 'ERROR:'+(e&&e.message?e.message:e);}}"
                        + "</script></body></html>";
                    await NavigateToStringAndWaitAsync(page);
                    var result = await InvokeScriptWithTimeoutAsync("douyuSign", new[] { rid, did, time }, 10);
                    LogHelper.Log("WebViewDouyuSignRunner result length: " + (result?.Length ?? 0), LogType.DEBUG);
                    return string.IsNullOrEmpty(result) ? "ERROR:签名结果为空" : result;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (retryOnFailure && IsRecoverableWebViewException(ex))
                {
                    LogHelper.Log("WebViewDouyuSignRunner recoverable error, resetting WebView", LogType.DEBUG);
                    await ResetWebViewAsync().ConfigureAwait(false);
                    releasedForRetry = true;
                    _execSync.Release();
                    return await ExecuteInternalAsync(html, rid, retryOnFailure: false).ConfigureAwait(false);
                }

                LogHelper.Log("WebViewDouyuSignRunner error: " + ex.Message, LogType.ERROR, ex);
                return "ERROR:" + ex.Message;
            }
            finally
            {
                if (!releasedForRetry)
                {
                    _execSync.Release();
                }
            }
        }

        private async Task NavigateToStringAndWaitAsync(string page)
        {
            var tcs = new TaskCompletionSource<bool>();
            TypedEventHandler<WebView, WebViewNavigationCompletedEventArgs> handler = null;
            handler = (s, e) =>
            {
                _webView.NavigationCompleted -= handler;
                if (e.IsSuccess)
                {
                    tcs.TrySetResult(true);
                }
                else
                {
                    tcs.TrySetException(new Exception("签名页导航失败: " + e.WebErrorStatus));
                }
            };
            _webView.NavigationCompleted += handler;
            _webView.NavigateToString(page);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (completed != tcs.Task)
            {
                _webView.NavigationCompleted -= handler;
                throw new TimeoutException("签名页导航超时");
            }
            await tcs.Task;
        }

        private Task EnsureInitializedAsync()
        {
            if (_initialized)
            {
                return Task.CompletedTask;
            }

            lock (_initSync)
            {
                if (_initialized)
                {
                    return Task.CompletedTask;
                }

                if (_initializationTask == null)
                {
                    _initializationTask = InitializeAsync();
                }

                return _initializationTask;
            }
        }

        private async Task InitializeAsync()
        {
            await RunOnUiThreadAsync(async () =>
            {
                EnsureHostContainer();

                _webView = new WebView(WebViewExecutionMode.SeparateThread)
                {
                    Visibility = Visibility.Collapsed,
                    Width = 1,
                    Height = 1,
                    IsHitTestVisible = false
                };

                _hostContainer.Children.Add(_webView);
                await NavigateToBlankAsync();
            }).ConfigureAwait(false);

            _initialized = true;
        }

        private async Task ResetWebViewAsync()
        {
            await RunOnUiThreadAsync(() =>
            {
                if (_webView != null)
                {
                    _hostContainer.Children.Remove(_webView);
                    _webView = null;
                }
                if (_hostPopup != null)
                {
                    _hostPopup.IsOpen = false;
                }
                System.Diagnostics.Trace.WriteLine("[WebViewDouyuSignRunner.ResetWebViewAsync] WebView 和 Popup 已清理");

                _initialized = false;
                _initializationTask = null;
            }).ConfigureAwait(false);

            await EnsureInitializedAsync().ConfigureAwait(false);
        }

        private Task NavigateToBlankAsync()
        {
            var tcs = new TaskCompletionSource<bool>();

            TypedEventHandler<WebView, WebViewNavigationCompletedEventArgs> handler = null;
            handler = (s, e) =>
            {
                _webView.NavigationCompleted -= handler;
                tcs.TrySetResult(true);
            };

            _webView.NavigationCompleted += handler;
            _webView.NavigateToString("<html><head><meta charset='utf-8'></head><body></body></html>");
            return tcs.Task;
        }

        private void EnsureHostContainer()
        {
            if (_hostPopup != null)
            {
                return;
            }

            _hostContainer = new Grid
            {
                Width = 1,
                Height = 1,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };

            _hostPopup = new Popup
            {
                Child = _hostContainer,
                IsHitTestVisible = false,
                IsOpen = true
            };
        }

        private async Task<string> InvokeScriptWithTimeoutAsync(string function, string[] args, int timeoutSeconds)
        {
            var scriptTask = _webView.InvokeScriptAsync(function, args).AsTask();
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(timeoutSeconds));
            var completedTask = await Task.WhenAny(scriptTask, timeoutTask);
            if (completedTask == timeoutTask)
            {
                System.Diagnostics.Trace.WriteLine("[WebViewDouyuSignRunner] 脚本执行超时（" + timeoutSeconds + "秒）");
                throw new TimeoutException("脚本执行超时（" + timeoutSeconds + "秒）");
            }
            return await scriptTask;
        }

        private static string EscapeJsString(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("'", "\\'")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }

        private static bool IsRecoverableWebViewException(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            if (ex is COMException comEx)
            {
                var hr = comEx.HResult;
                return hr == unchecked((int)0x80020101) || hr == unchecked((int)0x8001010E);
            }

            return IsRecoverableWebViewException(ex.InnerException);
        }

        private Task RunOnUiThreadAsync(Action action)
        {
            if (_dispatcher == null)
            {
                throw new InvalidOperationException("UI dispatcher is not available.");
            }

            if (_dispatcher.HasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }

            return _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action()).AsTask();
        }

        private Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> func)
        {
            if (_dispatcher == null)
            {
                throw new InvalidOperationException("UI dispatcher is not available.");
            }

            if (_dispatcher.HasThreadAccess)
            {
                return func();
            }

            var tcs = new TaskCompletionSource<T>();
            _dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    var result = await func();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }).AsTask();

            return tcs.Task;
        }
    }
}
