using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.IO;

using Newtonsoft;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

using KomeTube.Kernel.YtLiveChatDataModel;
using System.Windows.Documents;
using static System.Net.Mime.MediaTypeNames;
using Newtonsoft.Json.Linq;
using System.Collections;

namespace KomeTube.Kernel
{
    public class CommentLoader
    {
        #region Private Member

        private const int DefaultPollIntervalMs = 1000;
        private const int InitialRetryDelayMs = 1000;
        private const int MaxRetryDelayMs = 30000;
        private const int MaxConsecutiveFailures = 5;

        /// <summary>
        /// 支援解析video id的網址格式（依序嘗試）：
        /// 1. https://www.youtube.com/watch?v=VIDEO_ID
        /// 2. https://youtu.be/VIDEO_ID
        /// 3. https://www.youtube.com/live/VIDEO_ID
        /// 4. https://m.youtube.com/watch?v=VIDEO_ID
        /// </summary>
        private static readonly Regex[] VideoIdPatterns = new Regex[]
        {
            new Regex(@"[?&]v=(?<vid>[A-Za-z0-9_-]{11})", RegexOptions.Compiled),
            new Regex(@"youtu\.be/(?<vid>[A-Za-z0-9_-]{11})", RegexOptions.Compiled),
            new Regex(@"youtube\.com/live/(?<vid>[A-Za-z0-9_-]{11})", RegexOptions.Compiled),
        };

        private enum GetCommentsErrorType
        {
            None,
            Transient,
            RateLimited,
            ContinuationInvalid,
        }

        private struct CommentsResult
        {
            public List<CommentData> Comments;
            public String Continuation;
            public int TimeoutMs;
            public GetCommentsErrorType ErrorType;
            public String ErrorMessage;
        }

        private static readonly HashSet<string> _ignoredActionMetadataKeys = new HashSet<string>
        {
            "clickTrackingParams",
        };

        private readonly Dictionary<string, Func<JObject, CommentData>> _actionDispatchTable;
        private readonly Dictionary<string, Action<CommentData, JToken>> _addItemRendererDispatchTable;
        private readonly Dictionary<string, Action<CommentData, JToken>> _replaceItemRendererDispatchTable;

        private String _videoUrl;
        private readonly CookieContainer _cookieContainer;
        private readonly HttpClientHandler _httpClientHandler;
        private readonly HttpClient _httpClient;
        private InnerTubeContextData _innerContextData;
        private readonly Object _lockContinuation;

        private Task _mainTask;
        private CancellationTokenSource _mainTaskCancelTS;

#if DEBUG
        /// <summary>
        /// Debug 用：是否將 get_live_chat 原始 JSON 回應寫入 logs。可由 UI 即時開關，預設關閉。
        /// </summary>
        public bool IsJsonLogEnabled { get; set; }
        private static readonly Object _liveChatJsonLogLock = new object();
        private readonly String _liveChatJsonLogPath;
        /// <summary>
        /// 離線回放期間暫停寫入 livechat JSON log，避免 unknown key 灌爆 logs。
        /// </summary>
        private bool _suppressLiveChatJsonLog;
#endif

        #endregion Private Member

        #region Constructor

        public CommentLoader()
        {
            _videoUrl = "";
            _lockContinuation = new object();
            _cookieContainer = new CookieContainer();
            _httpClientHandler = new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = _cookieContainer,
            };
            _httpClient = new HttpClient(_httpClientHandler);
            _httpClient.DefaultRequestHeaders.Add("User-Agent", @"Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:59.0) Gecko/20100101 Firefox/59.0");

            _actionDispatchTable = new Dictionary<string, Func<JObject, CommentData>>
            {
                { "addChatItemAction", ParseAddChatItemAction },
                { "replaceChatItemAction", ParseReplaceChatItemAction },
                { "removeChatItemAction", ParseRemoveChatItemAction },
                { "removeChatItemByAuthorAction", ParseRemoveChatItemByAuthorAction },
            };

            _addItemRendererDispatchTable = new Dictionary<string, Action<CommentData, JToken>>
            {
                { "liveChatTextMessageRenderer", (cmt, token) => ParseTextMessage(cmt.addChatItemAction.item.liveChatTextMessageRenderer, token) },
                { "liveChatPaidMessageRenderer", (cmt, token) => ParsePaidMessage(cmt.addChatItemAction.item.liveChatPaidMessageRenderer, token) },
                { "liveChatMembershipItemRenderer", (cmt, token) => ParseMembershipItem(cmt.addChatItemAction.item.liveChatMembershipItemRenderer, token) },
                { "liveChatSponsorshipsGiftRedemptionAnnouncementRenderer", (cmt, token) => ParseGiftRedemptionAnnouncement(cmt.addChatItemAction.item.liveChatSponsorshipsGiftRedemptionAnnouncementRenderer, token) },
                { "liveChatSponsorshipsGiftPurchaseAnnouncementRenderer", (cmt, token) => ParseGiftPurchaseAnnouncement(cmt.addChatItemAction.item.liveChatSponsorshipsGiftPurchaseAnnouncementRenderer, token) },
                { "liveChatPaidStickerRenderer", (cmt, token) => ParsePaidSticker(cmt.addChatItemAction.item.liveChatPaidStickerRenderer, token) },
                { "giftMessageViewModel", (cmt, token) => ParseGiftMessageViewModel(cmt.addChatItemAction.item.giftMessageViewModel, token) },
            };

            _replaceItemRendererDispatchTable = new Dictionary<string, Action<CommentData, JToken>>
            {
                { "liveChatTextMessageRenderer", (cmt, token) => ParseTextMessage(cmt.replaceChatItemAction.replacementItem.liveChatTextMessageRenderer, token) },
            };
#if DEBUG
            _liveChatJsonLogPath = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "logs",
                String.Format("livechat_{0}.jsonl", DateTime.Now.ToString("yyyyMMdd_HHmmss")));
#endif
        }

        #endregion Constructor

        #region Public Member

        /// <summary>
        /// 使用者輸入的直播影片網址
        /// </summary>
        public String VideoUrl
        {
            get
            {
                return _videoUrl;
            }

            set
            {
                _videoUrl = value;
            }
        }

        /// <summary>
        /// 當前的continuation資料，用來取得下次留言列表
        /// </summary>
        public String CurrentContinuation
        {
            get
            {
                lock (_lockContinuation)
                {
                    return _innerContextData.continuation;
                }
            }

            set
            {
                lock (_lockContinuation)
                {
                    _innerContextData.continuation = value;
                }
            }
        }

        /// <summary>
        /// CommentLoader當前執行狀態
        /// </summary>
        public CommentLoaderStatus Status { get; private set; }

        #endregion Public Member

        #region Public Method

        /// <summary>
        /// 開始讀取留言
        /// <para>請監聽OnCommentsReceive事件取得留言列表</para>
        /// </summary>
        /// <param name="url">Youtube直播影片位址</param>
        public void Start(String url)
        {
            if (_mainTask != null
                && !_mainTask.IsCompleted)
            {
                //若任務仍在執行則不再重複啟動
                return;
            }

            _mainTaskCancelTS = new CancellationTokenSource();
            _mainTask = Task.Run(() => StartGetComments(url))
                .ContinueWith(StartGetCommentsCompleted);
        }

        /// <summary>
        /// 停止取得留言
        /// </summary>
        public void Stop()
        {
            if (_mainTaskCancelTS != null)
            {
                //停止取得留言
                _mainTaskCancelTS.Cancel();
                RaiseStatusChanged(CommentLoaderStatus.StopRequested);
            }
        }

        /// <summary>
        /// 從 jsonl 檔離線回放留言。每行視為一次 get_live_chat 回應，透過 OnCommentsReceive 送出。
        /// <para>請監聽OnCommentsReceive事件取得留言列表</para>
        /// </summary>
        /// <param name="filePath">jsonl 檔案路徑</param>
        public void LoadCommentsFromJsonl(String filePath)
        {
            if (_mainTask != null
                && !_mainTask.IsCompleted)
            {
                //若任務仍在執行則不再重複啟動
                return;
            }

            _mainTaskCancelTS = new CancellationTokenSource();
            CancellationToken cancellationToken = _mainTaskCancelTS.Token;
            _mainTask = Task.Run(() => ReplayCommentsFromJsonl(filePath, cancellationToken))
                .ContinueWith(StartGetCommentsCompleted);
        }

        #endregion Public Method

        #region Private Method

        /// <summary>
        /// 從影片位址解析vid後取得聊天室位址
        /// </summary>
        /// <param name="videoUrl">影片位址</param>
        /// <returns>回傳聊天室位址，若失敗則發出CanNotGetLiveChatUrl Error事件，並回傳空字串</returns>
        private String GetLiveChatRoomUrl(String videoUrl)
        {
            String ret = "";
            String vid = ExtractVideoId(videoUrl);

            if (vid == "")
            {
                Debug.WriteLine(String.Format("[GetLiveChatRoomUrl] 無法取得聊天室位址. URL={0}", videoUrl));
                RaiseError(CommentLoaderErrorCode.CanNotGetLiveChatUrl, videoUrl);
                return "";
            }
            else
            {
                ret = String.Format("https://www.youtube.com/live_chat?v={0}&is_popout=1", vid);
            }

            return ret;
        }

        /// <summary>
        /// 從常見的YouTube網址格式（watch?v=、youtu.be/、/live/，含m.youtube.com）解析出video id
        /// </summary>
        /// <param name="videoUrl">使用者輸入的影片位址</param>
        /// <returns>解析成功回傳11碼video id，失敗回傳空字串</returns>
        private String ExtractVideoId(String videoUrl)
        {
            if (String.IsNullOrWhiteSpace(videoUrl))
            {
                return "";
            }

            String trimmedUrl = videoUrl.Trim();

            foreach (Regex pattern in VideoIdPatterns)
            {
                Match match = pattern.Match(trimmedUrl);
                if (match.Success)
                {
                    return match.Groups["vid"].Value;
                }
            }

            return "";
        }

        /// <summary>
        /// 取得Youtube API 'get_live_chat'的位址
        /// </summary>
        /// <param name="apiKey">YtCfg資料中INNERTUBE_API_KEY參數。此參數應從ParseLiveChatHtml或GetComment方法取得</param>
        /// <returns>回傳Youtube API 'get_live_chat'的位址</returns>
        private String GetLiveChatUrl(String apiKey)
        {
            string ret = @"https://www.youtube.com/youtubei/v1/live_chat/get_live_chat?key=" + apiKey;

            return ret;
        }

        /// <summary>
        /// 開始取得留言，此方法將會進入長時間迴圈，若要停止請使用_mainTaskCancelTS發出cancel請求
        /// </summary>
        /// <param name="url">直播影片位址</param>
        private async Task StartGetComments(String url)
        {
            RaiseStatusChanged(CommentLoaderStatus.Started);

            CancellationToken cancellationToken = _mainTaskCancelTS.Token;

            //取得聊天室位址
            String liveChatRoomUrl = GetLiveChatRoomUrl(url);
            if (liveChatRoomUrl == "")
            {
                Debug.WriteLine(String.Format("[StartGetComments] GetLiveChatRoomUrl無法取得html內容"));
                return;
            }

            //取得continuation和第一次訪問的留言列表
            CommentsResult firstResult = await ParseLiveChatHtml(liveChatRoomUrl, cancellationToken);
            String continuation = firstResult.Continuation;
            if (String.IsNullOrEmpty(continuation))
            {
                Debug.WriteLine(String.Format("[StartGetComments] ParseLiveChatHtml無法取得continuation參數"));
                return;
            }

            this.VideoUrl = url;
            RaiseCommentsReceive(firstResult.Comments);

            //持續取得留言
            int consecutiveFailures = 0;
            int currentBackoffMs = InitialRetryDelayMs;

            while (!cancellationToken.IsCancellationRequested)
            {
                CommentsResult result = await GetComments(continuation, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (result.Comments != null)
                {
                    // 成功取得回應，重置退避狀態並更新 continuation
                    consecutiveFailures = 0;
                    currentBackoffMs = InitialRetryDelayMs;
                    continuation = result.Continuation;

                    if (result.Comments.Count > 0)
                    {
                        RaiseCommentsReceive(result.Comments);
                    }

                    try
                    {
                        await Task.Delay(result.TimeoutMs, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                // 取得留言失敗且非取消，依錯誤類型處理
                if (result.ErrorType == GetCommentsErrorType.ContinuationInvalid)
                {
                    String errMsg = String.IsNullOrEmpty(result.ErrorMessage)
                        ? "continuation失效"
                        : result.ErrorMessage;
                    Debug.WriteLine(String.Format("[StartGetComments] {0}", errMsg));
                    RaiseError(CommentLoaderErrorCode.GetCommentsError, errMsg);
                    break;
                }

                consecutiveFailures++;
                if (consecutiveFailures > MaxConsecutiveFailures)
                {
                    String errMsg = String.IsNullOrEmpty(result.ErrorMessage)
                        ? String.Format("連續取得留言失敗超過 {0} 次", MaxConsecutiveFailures)
                        : String.Format("連續取得留言失敗超過 {0} 次: {1}", MaxConsecutiveFailures, result.ErrorMessage);
                    Debug.WriteLine(String.Format("[StartGetComments] {0}", errMsg));
                    RaiseError(CommentLoaderErrorCode.GetCommentsError, errMsg);
                    break;
                }

                int delayMs;
                if (result.ErrorType == GetCommentsErrorType.RateLimited)
                {
                    // 被 YouTube 限制 (HTTP 403/429)：退避時間加倍（上限 MaxRetryDelayMs）
                    delayMs = Math.Min(currentBackoffMs * 2, MaxRetryDelayMs);
                    currentBackoffMs = delayMs;
                }
                else
                {
                    delayMs = currentBackoffMs;
                    currentBackoffMs = Math.Min(currentBackoffMs * 2, MaxRetryDelayMs);
                }

                Debug.WriteLine(String.Format(
                    "[StartGetComments] GetComments 失敗 ({0})，第 {1}/{2} 次重試，等待 {3}ms。原因: {4}",
                    result.ErrorType,
                    consecutiveFailures,
                    MaxConsecutiveFailures,
                    delayMs,
                    result.ErrorMessage));

                try
                {
                    await Task.Delay(delayMs, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>
        /// 取得留言的Task結束(StartGetComments方法結束)
        /// </summary>
        /// <param name="sender">已完成的Task</param>
        private void StartGetCommentsCompleted(Task sender)
        {
            if (sender.IsFaulted)
            {
                //取得留言時發生其他exception造成Task結束
                RaiseError(CommentLoaderErrorCode.GetCommentsError, sender.Exception.Message);
            }

            RaiseStatusChanged(CommentLoaderStatus.Completed);
        }

        /// <summary>
        /// 取得第一次訪問的cookie資料，並在html中取出ytcfg資料與window["ytInitialData"] 後方的json code，並解析出continuation
        /// </summary>
        /// <param name="liveChatUrl">聊天室位址</param>
        /// <param name="cancellationToken">取消權杖</param>
        /// <returns>回傳初始留言列表與continuation參數值</returns>
        private async Task<CommentsResult> ParseLiveChatHtml(String liveChatUrl, CancellationToken cancellationToken)
        {
            String htmlContent = "";
            String continuation = "";
            List<CommentData> initComments = new List<CommentData>();

            RaiseStatusChanged(CommentLoaderStatus.GetLiveChatHtml);

            //取得HTML內容
            try
            {
                using (HttpResponseMessage respMsg = await _httpClient.GetAsync(liveChatUrl, cancellationToken))
                {
                    respMsg.EnsureSuccessStatusCode();
                    htmlContent = await respMsg.Content.ReadAsStringAsync();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CommentsResult { Comments = null, Continuation = "", TimeoutMs = DefaultPollIntervalMs };
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format("[ParseLiveChatHtml] 無法取得聊天室HTML內容. Excetion:{0}", e.Message));
                RaiseError(CommentLoaderErrorCode.CanNotGetLiveChatHtml, e.Message);
                return new CommentsResult { Comments = null, Continuation = "", TimeoutMs = DefaultPollIntervalMs };
            }

            //解析YtCfg
            RaiseStatusChanged(CommentLoaderStatus.ParseYtCfgData);
            string strCfg = ParseYtCfg(htmlContent);
            if (strCfg == null)
            {
                Debug.WriteLine(String.Format("[ParseLiveChatHtml] 無法解析YtCfg. HTML content:{0}", htmlContent));
                RaiseError(CommentLoaderErrorCode.CanNotParseYtCfg, htmlContent);
                return new CommentsResult { Comments = null, Continuation = "", TimeoutMs = DefaultPollIntervalMs };
            }
            //解析inner context data
            _innerContextData = ParseInnerContextData(strCfg);

            //解析HTML
            RaiseStatusChanged(CommentLoaderStatus.ParseLiveChatHtml);
            Match match = Regex.Match(htmlContent, "window\\[\"ytInitialData\"\\] = ({.+});\\s*</script>", RegexOptions.Singleline);
            if (!match.Success)
            {
                Debug.WriteLine(String.Format("[ParseLiveChatHtml] 無法解析HTML. HTML content:{0}", htmlContent));
                RaiseError(CommentLoaderErrorCode.CanNotParseLiveChatHtml, htmlContent);
                return new CommentsResult { Comments = null, Continuation = "", TimeoutMs = DefaultPollIntervalMs };
            }

            //解析json data
            String ytInitialData = match.Groups[1].Value;
            dynamic jsonData;
            try
            {
                jsonData = JsonConvert.DeserializeObject<Dictionary<String, dynamic>>(ytInitialData);

                var data = jsonData["contents"]["liveChatRenderer"]["continuations"][0]["invalidationContinuationData"];
                if (data == null)
                {
                    data = jsonData["contents"]["liveChatRenderer"]["continuations"][0]["timedContinuationData"];
                }
                continuation = Convert.ToString(JsonHelper.TryGetValue(data, "continuation", ""));
                _innerContextData.continuation = continuation;

                var actions = jsonData["contents"]["liveChatRenderer"]["actions"];
#if DEBUG
                WriteLiveChatJsonLog(actions == null ? "null" : JsonConvert.SerializeObject(actions), "initial");
#endif
                initComments = ParseComment(actions);
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format("[ParseLiveChatHtml] 無法解析json data:{0}", e.Message));
                RaiseError(CommentLoaderErrorCode.CanNotParseLiveChatHtml, ytInitialData);
                return new CommentsResult { Comments = null, Continuation = "", TimeoutMs = DefaultPollIntervalMs };
            }

            return new CommentsResult { Comments = initComments, Continuation = continuation, TimeoutMs = DefaultPollIntervalMs };
        }

        /// <summary>
        /// 從第一次訪問的html內容解析出ytcfg字串
        /// </summary>
        /// <param name="liveChatHtml"></param>
        /// <returns></returns>
        private string ParseYtCfg(string liveChatHtml)
        {
            var match = Regex.Match(liveChatHtml, "ytcfg\\.set\\(({.+?})\\);", RegexOptions.Singleline);
            if (!match.Success)
            {
                return null;
            }

            try
            {
                var ytCfg = match.Groups[1].Value;
                dynamic d = JsonConvert.DeserializeObject(ytCfg);
                var matches = Regex.Matches(liveChatHtml, "ytcfg\\.set\\(\"([^\"]+)\",\\s*(.+?)\\);?\\r?\n", RegexOptions.Singleline);
                foreach (Match m in matches)
                {
                    var key = m.Groups[1].Value;
                    var value = m.Groups[2].Value;
                    var s = "{\"" + key + "\":" + value + "}";
                    var obb = JsonConvert.DeserializeObject(s);
                    d.Merge(obb);
                }
                return d.ToString(Formatting.None);
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format($"[ParseYtCfg] 無法解析YtCfg資料:{e.Message}"));
                return null;
            }
        }

        /// <summary>
        /// 從YtCfg字串解析inner context資料供取得留言使用
        /// </summary>
        /// <param name="strCfg"></param>
        /// <returns></returns>
        private InnerTubeContextData ParseInnerContextData(string strCfg)
        {
            InnerTubeContextData ret = new InnerTubeContextData();
            dynamic jsonData = JsonConvert.DeserializeObject<Dictionary<String, dynamic>>(strCfg);

            ret.INNERTUBE_API_KEY = Convert.ToString(JsonHelper.TryGetValue(jsonData, "INNERTUBE_API_KEY", ""));

            ret.context.clickTracking.clickTrackingParams = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.clickTracking.clickTrackingParams", ""));

            ret.context.request.useSsl = Convert.ToBoolean(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.request.useSsl", false));

            ret.context.client.browserName = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.browserName", ""));
            ret.context.client.browserVersion = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.browserVersion", ""));
            ret.context.client.clientFormFactor = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.clientFormFactor", ""));
            ret.context.client.clientName = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.clientName", ""));
            ret.context.client.clientVersion = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.clientVersion", ""));
            ret.context.client.deviceMake = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.deviceMake", ""));
            ret.context.client.deviceModel = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.deviceModel", ""));
            ret.context.client.gl = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.gl", ""));
            ret.context.client.hl = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.hl", ""));
            ret.context.client.originalUrl = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.originalUrl", ""));
            ret.context.client.osName = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.osName", ""));
            ret.context.client.osVersion = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.osVersion", ""));
            ret.context.client.platform = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.platform", ""));
            ret.context.client.remoteHost = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.remoteHost", ""));
            ret.context.client.userAgent = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.userAgent", ""));
            ret.context.client.visitorData = Convert.ToString(JsonHelper.TryGetValueByXPath(jsonData, "INNERTUBE_CONTEXT.client.visitorData", ""));

            return ret;
        }

        /// <summary>
        /// 利用Youtube API 'get_live_chat'取得聊天室留言，並解析continuation參數供下次取得留言使用
        /// </summary>
        /// <param name="continuation">Continuation參數</param>
        /// <param name="cancellationToken">取消權杖</param>
        /// <returns>成功時回傳留言資料（無新留言為空清單）、下次continuation與輪詢間隔；失敗或取消則Comments為null並附帶ErrorType。</returns>
        private async Task<CommentsResult> GetComments(String continuation, CancellationToken cancellationToken)
        {
            if (String.IsNullOrEmpty(continuation))
            {
                return new CommentsResult
                {
                    Comments = null,
                    Continuation = "",
                    TimeoutMs = DefaultPollIntervalMs,
                    ErrorType = GetCommentsErrorType.ContinuationInvalid,
                    ErrorMessage = "continuation參數錯誤",
                };
            }

            RaiseStatusChanged(CommentLoaderStatus.GetComments);

            String chatUrl = GetLiveChatUrl(_innerContextData.INNERTUBE_API_KEY);
            List<CommentData> ret = null;
            String nextContinuation = "";
            int timeoutMs = DefaultPollIntervalMs;
            String resp = "";

            try
            {
                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, chatUrl))
                {
                    request.Headers.Add("Origin", "https://www.youtube.com");
                    request.Content = new StringContent(_innerContextData.ToString(), Encoding.UTF8, "application/json");

                    //取得聊天室留言
                    using (HttpResponseMessage respMsg = await _httpClient.SendAsync(request, cancellationToken))
                    {
                        int statusCode = (int)respMsg.StatusCode;
                        if (!respMsg.IsSuccessStatusCode)
                        {
                            String httpErrMsg = String.Format("HTTP {0} ({1})", statusCode, respMsg.ReasonPhrase);
                            Debug.WriteLine(String.Format("[GetComments] HTTP 錯誤: {0}", httpErrMsg));

                            if (statusCode == 403 || statusCode == 429)
                            {
                                return new CommentsResult
                                {
                                    Comments = null,
                                    Continuation = continuation,
                                    TimeoutMs = DefaultPollIntervalMs,
                                    ErrorType = GetCommentsErrorType.RateLimited,
                                    ErrorMessage = httpErrMsg,
                                };
                            }

                            if ((statusCode >= 500 && statusCode <= 599) || statusCode == 408)
                            {
                                return new CommentsResult
                                {
                                    Comments = null,
                                    Continuation = continuation,
                                    TimeoutMs = DefaultPollIntervalMs,
                                    ErrorType = GetCommentsErrorType.Transient,
                                    ErrorMessage = httpErrMsg,
                                };
                            }

                            return new CommentsResult
                            {
                                Comments = null,
                                Continuation = "",
                                TimeoutMs = DefaultPollIntervalMs,
                                ErrorType = GetCommentsErrorType.ContinuationInvalid,
                                ErrorMessage = httpErrMsg,
                            };
                        }

                        resp = await respMsg.Content.ReadAsStringAsync();
                    }
                }
#if DEBUG
                WriteLiveChatJsonLog(resp, "polling");
#endif

                CommentsResult parsed = ParseGetLiveChatResponseJson(resp);
                if (parsed.Comments == null)
                {
                    Debug.WriteLine("[GetComments] 無法解析 JSON 回應（結果為 null）");
                    return new CommentsResult
                    {
                        Comments = null,
                        Continuation = continuation,
                        TimeoutMs = DefaultPollIntervalMs,
                        ErrorType = GetCommentsErrorType.Transient,
                        ErrorMessage = String.IsNullOrEmpty(parsed.ErrorMessage) ? "回應 JSON 為空" : parsed.ErrorMessage,
                    };
                }

                nextContinuation = parsed.Continuation;
                if (String.IsNullOrEmpty(nextContinuation))
                {
                    Debug.WriteLine("[GetComments] 回應中缺少有效的 timedContinuationData / invalidationContinuationData");
                    return new CommentsResult
                    {
                        Comments = null,
                        Continuation = "",
                        TimeoutMs = DefaultPollIntervalMs,
                        ErrorType = GetCommentsErrorType.ContinuationInvalid,
                        ErrorMessage = "continuation已失效（回應中無有效的 continuation 資料）",
                    };
                }

                timeoutMs = parsed.TimeoutMs;
                ret = parsed.Comments;
                _innerContextData.continuation = nextContinuation;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CommentsResult
                {
                    Comments = null,
                    Continuation = continuation,
                    TimeoutMs = DefaultPollIntervalMs,
                    ErrorType = GetCommentsErrorType.None,
                    ErrorMessage = null,
                };
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format("[GetComments] 無法取得聊天室留言. Exception:{0}", e.Message));
                return new CommentsResult
                {
                    Comments = null,
                    Continuation = continuation,
                    TimeoutMs = DefaultPollIntervalMs,
                    ErrorType = GetCommentsErrorType.Transient,
                    ErrorMessage = e.Message,
                };
            }

            return new CommentsResult
            {
                Comments = ret,
                Continuation = nextContinuation,
                TimeoutMs = timeoutMs,
                ErrorType = GetCommentsErrorType.None,
                ErrorMessage = null,
            };
        }

        /// <summary>
        /// 將 get_live_chat 回應 JSON 解析為留言列表、continuation 與輪詢間隔。
        /// 不經過 HttpClient，可供線上輪詢與離線回放共用。頂層額外欄位（如 file_time、status）會被忽略。
        /// </summary>
        /// <param name="json">get_live_chat 回應 JSON 字串</param>
        /// <returns>解析結果。JSON 為空時 Comments 為 null。</returns>
        private CommentsResult ParseGetLiveChatResponseJson(String json)
        {
            Dictionary<String, dynamic> jsonData = JsonConvert.DeserializeObject<Dictionary<String, dynamic>>(json);
            if (jsonData == null)
            {
                return new CommentsResult
                {
                    Comments = null,
                    Continuation = "",
                    TimeoutMs = DefaultPollIntervalMs,
                    ErrorType = GetCommentsErrorType.Transient,
                    ErrorMessage = "回應 JSON 為空",
                };
            }

            String nextContinuation = "";
            int timeoutMs = DefaultPollIntervalMs;

            dynamic continuationObj = JsonHelper.TryGetValueByXPath(
                jsonData,
                "continuationContents.liveChatContinuation.continuations.0",
                null);
            dynamic invalidationData = continuationObj != null
                ? JsonHelper.TryGetValue(continuationObj, "invalidationContinuationData", null)
                : null;
            dynamic timedData = continuationObj != null
                ? JsonHelper.TryGetValue(continuationObj, "timedContinuationData", null)
                : null;

            if (invalidationData != null)
            {
                nextContinuation = Convert.ToString(JsonHelper.TryGetValue(invalidationData, "continuation", ""));
            }
            if (String.IsNullOrEmpty(nextContinuation) && timedData != null)
            {
                nextContinuation = Convert.ToString(JsonHelper.TryGetValue(timedData, "continuation", ""));
            }

            if (timedData != null)
            {
                int parsedTimeoutMs;
                object rawTimeoutMs = JsonHelper.TryGetValue(timedData, "timeoutMs", null);
                if (rawTimeoutMs != null
                    && Int32.TryParse(Convert.ToString(rawTimeoutMs), out parsedTimeoutMs)
                    && parsedTimeoutMs > 0)
                {
                    timeoutMs = parsedTimeoutMs;
                }
            }

            dynamic commentActions = JsonHelper.TryGetValueByXPath(
                jsonData,
                "continuationContents.liveChatContinuation.actions",
                null);
            List<CommentData> comments = ParseComment(commentActions) ?? new List<CommentData>();

            return new CommentsResult
            {
                Comments = comments,
                Continuation = nextContinuation,
                TimeoutMs = timeoutMs,
                ErrorType = GetCommentsErrorType.None,
                ErrorMessage = null,
            };
        }

        /// <summary>
        /// 逐行讀取 jsonl 並將每行當作一次輪詢回應解析後送出。單行失敗會記錄並繼續。
        /// </summary>
        /// <param name="filePath">jsonl 檔案路徑</param>
        /// <param name="cancellationToken">取消權杖</param>
        private async Task ReplayCommentsFromJsonl(String filePath, CancellationToken cancellationToken)
        {
            RaiseStatusChanged(CommentLoaderStatus.Started);
            RaiseStatusChanged(CommentLoaderStatus.GetComments);

#if DEBUG
            _suppressLiveChatJsonLog = true;
#endif
            try
            {
                if (String.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    String errMsg = String.Format("找不到 jsonl 檔案: {0}", filePath);
                    Debug.WriteLine(String.Format("[ReplayCommentsFromJsonl] {0}", errMsg));
                    RaiseError(CommentLoaderErrorCode.GetCommentsError, errMsg);
                    return;
                }

                using (StreamReader reader = new StreamReader(filePath, Encoding.UTF8))
                {
                    int lineNumber = 0;
                    String line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        lineNumber++;
                        if (String.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        try
                        {
                            CommentsResult parsed = ParseGetLiveChatResponseJson(line);
                            if (parsed.Comments == null)
                            {
                                Debug.WriteLine(String.Format(
                                    "[ReplayCommentsFromJsonl] 第 {0} 行 JSON 為空，已略過",
                                    lineNumber));
                            }
                            else if (parsed.Comments.Count > 0)
                            {
                                RaiseCommentsReceive(parsed.Comments);
                            }
                        }
                        catch (Exception e)
                        {
                            Debug.WriteLine(String.Format(
                                "[ReplayCommentsFromJsonl] 第 {0} 行解析失敗，已略過. Exception:{1}",
                                lineNumber,
                                e.Message));
                        }

                        try
                        {
                            await Task.Delay(1, cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format("[ReplayCommentsFromJsonl] 無法讀取 jsonl. Exception:{0}", e.Message));
                RaiseError(CommentLoaderErrorCode.GetCommentsError, e.Message);
            }
            finally
            {
#if DEBUG
                _suppressLiveChatJsonLog = false;
#endif
            }
        }

#if DEBUG
        /// <summary>
        /// 將聊天室原始 JSON 以 JSONL 格式附加寫入 log，並加上 source 欄位。寫入失敗不影響後續解析。
        /// </summary>
        /// <param name="json">原始 JSON 字串</param>
        /// <param name="source">紀錄來源，initial 或 polling</param>
        private void WriteLiveChatJsonLog(String json, String source)
        {
            if (!IsJsonLogEnabled || _suppressLiveChatJsonLog)
            {
                return;
            }

            if (json == null)
            {
                json = "";
            }

            try
            {
                String logDir = Path.GetDirectoryName(_liveChatJsonLogPath);
                if (!Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }

                String payload = json.Replace("\r", "").Replace("\n", "").Trim();
                String line;
                if (payload.StartsWith("{") && payload.EndsWith("}"))
                {
                    if (payload == "{}")
                    {
                        line = String.Format("{{\"source\":\"{0}\"}}", source);
                    }
                    else
                    {
                        line = String.Format("{{\"source\":\"{0}\",{1}", source, payload.Substring(1));
                    }
                }
                else if (payload.StartsWith("[") && payload.EndsWith("]"))
                {
                    line = String.Format("{{\"source\":\"{0}\",\"actions\":{1}}}", source, payload);
                }
                else
                {
                    line = String.Format("{{\"source\":\"{0}\",\"data\":{1}}}", source, JsonConvert.SerializeObject(payload));
                }

                lock (_liveChatJsonLogLock)
                {
                    File.AppendAllText(_liveChatJsonLogPath, line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine(String.Format("[WriteLiveChatJsonLog] 寫入 livechat JSON log 失敗. Exception:{0}", e.Message));
            }
        }
#endif

        /// <summary>
        /// 解析留言資訊（查表式分派至各 action / renderer parser）
        /// </summary>
        /// <param name="commentActions">json data.</param>
        /// <returns>成功則回傳留言列表，失敗則回傳null</returns>
        private List<CommentData> ParseComment(dynamic commentActions)
        {
            if (commentActions == null)
            {
                return null;
            }

            List<CommentData> ret = new List<CommentData>();
            for (int i = 0; i < commentActions.Count; i++)
            {
                JObject actionObj = commentActions[i] as JObject;
                if (actionObj == null)
                {
                    continue;
                }

                bool matchedAction = false;
                List<string> unknownActionKeys = null;

                foreach (JProperty prop in actionObj.Properties())
                {
                    if (_ignoredActionMetadataKeys.Contains(prop.Name))
                    {
                        continue;
                    }

                    Func<JObject, CommentData> actionHandler;
                    if (_actionDispatchTable.TryGetValue(prop.Name, out actionHandler))
                    {
                        matchedAction = true;
                        JObject payload = prop.Value as JObject;
                        if (payload != null)
                        {
                            CommentData cmt = actionHandler(payload);
                            if (cmt != null)
                            {
                                ret.Add(cmt);
                            }
                        }
                        break;
                    }

                    if (unknownActionKeys == null)
                    {
                        unknownActionKeys = new List<string>();
                    }
                    unknownActionKeys.Add(prop.Name);
                }

                if (!matchedAction && unknownActionKeys != null)
                {
                    foreach (string unknownKey in unknownActionKeys)
                    {
                        LogUnknownKey("action", unknownKey);
                    }
                }
            }
            return ret;
        }

        /// <summary>
        /// 解析 addChatItemAction，依 item 下實際存在的 renderer/viewModel key 分派
        /// </summary>
        private CommentData ParseAddChatItemAction(JObject actionPayload)
        {
            JObject itemObj = actionPayload["item"] as JObject;
            if (itemObj == null)
            {
                LogUnknownKey("addChatItemAction", "missing_item");
                return null;
            }

            List<string> unknownRendererKeys = null;
            foreach (JProperty prop in itemObj.Properties())
            {
                Action<CommentData, JToken> rendererHandler;
                if (_addItemRendererDispatchTable.TryGetValue(prop.Name, out rendererHandler))
                {
                    CommentData cmt = new CommentData();
                    cmt.addChatItemAction.clientId = Convert.ToString(JsonHelper.TryGetValue(actionPayload, "clientId", ""));
                    rendererHandler(cmt, prop.Value);
                    return cmt;
                }

                if (unknownRendererKeys == null)
                {
                    unknownRendererKeys = new List<string>();
                }
                unknownRendererKeys.Add(prop.Name);
            }

            if (unknownRendererKeys != null)
            {
                foreach (string unknownKey in unknownRendererKeys)
                {
                    LogUnknownKey("addChatItemAction.item", unknownKey);
                }
            }

            return null;
        }

        /// <summary>
        /// 解析 replaceChatItemAction，修正既有被無條件略過的 bug 並標記為已編輯
        /// </summary>
        private CommentData ParseReplaceChatItemAction(JObject actionPayload)
        {
            string targetItemId = Convert.ToString(JsonHelper.TryGetValue(actionPayload, "targetItemId", ""));
            JObject replacementItemObj = actionPayload["replacementItem"] as JObject;
            if (replacementItemObj == null)
            {
                LogUnknownKey("replaceChatItemAction", "missing_replacementItem");
                return null;
            }

            List<string> unknownRendererKeys = null;
            foreach (JProperty prop in replacementItemObj.Properties())
            {
                Action<CommentData, JToken> rendererHandler;
                if (_replaceItemRendererDispatchTable.TryGetValue(prop.Name, out rendererHandler))
                {
                    CommentData cmt = new CommentData();
                    cmt.replaceChatItemAction.targetItemId = targetItemId;
                    cmt.IsEdited = true;
                    rendererHandler(cmt, prop.Value);
                    return cmt;
                }

                if (unknownRendererKeys == null)
                {
                    unknownRendererKeys = new List<string>();
                }
                unknownRendererKeys.Add(prop.Name);
            }

            if (unknownRendererKeys != null)
            {
                foreach (string unknownKey in unknownRendererKeys)
                {
                    LogUnknownKey("replaceChatItemAction.replacementItem", unknownKey);
                }
            }

            return null;
        }

        /// <summary>
        /// 解析 removeChatItemAction，取出 targetItemId 並標記為已刪除
        /// </summary>
        private CommentData ParseRemoveChatItemAction(JObject actionPayload)
        {
            string targetItemId = Convert.ToString(JsonHelper.TryGetValue(actionPayload, "targetItemId", ""));
            if (String.IsNullOrEmpty(targetItemId))
            {
                LogUnknownKey("removeChatItemAction", "missing_targetItemId");
                return null;
            }

            CommentData cmt = new CommentData();
            cmt.removeChatItemAction.targetItemId = targetItemId;
            cmt.IsDeleted = true;
            return cmt;
        }

        /// <summary>
        /// 解析 removeChatItemByAuthorAction，取出被封鎖作者的 externalChannelId
        /// </summary>
        private CommentData ParseRemoveChatItemByAuthorAction(JObject actionPayload)
        {
            string externalChannelId = Convert.ToString(JsonHelper.TryGetValue(actionPayload, "externalChannelId", ""));
            if (String.IsNullOrEmpty(externalChannelId))
            {
                LogUnknownKey("removeChatItemByAuthorAction", "missing_externalChannelId");
                return null;
            }

            CommentData cmt = new CommentData();
            cmt.removeChatItemByAuthorAction.externalChannelId = externalChannelId;
            return cmt;
        }

        /// <summary>
        /// 解析新版 ViewModel 格式的禮物訊息 (giftMessageViewModel)
        /// </summary>
        private void ParseGiftMessageViewModel(GiftMessageViewModel giftMsgVm, dynamic giftVmData)
        {
            giftMsgVm.id = Convert.ToString(JsonHelper.TryGetValue(giftVmData, "id", ""));

            long timestampUsec = Convert.ToInt64(JsonHelper.TryGetValue(giftVmData, "timestampUsec", 0));
            if (timestampUsec <= 0)
            {
                timestampUsec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
            }
            giftMsgVm.timestampUsec = timestampUsec;

            giftMsgVm.authorName.content = Convert.ToString(JsonHelper.TryGetValueByXPath(giftVmData, "authorName.content", "")).Trim();
            giftMsgVm.text.content = Convert.ToString(JsonHelper.TryGetValueByXPath(giftVmData, "text.content", ""));
            giftMsgVm.giftImageA11yLabel = Convert.ToString(JsonHelper.TryGetValue(giftVmData, "giftImageA11yLabel", ""));

            giftMsgVm.authorAvatar.avatarViewModel.avatarImageSize = Convert.ToString(
                JsonHelper.TryGetValueByXPath(giftVmData, "authorAvatar.avatarViewModel.avatarImageSize", ""));
            giftMsgVm.authorAvatar.avatarViewModel.image.sources = ParseImageSources(
                JsonHelper.TryGetValueByXPath(giftVmData, "authorAvatar.avatarViewModel.image.sources", null));
            giftMsgVm.giftImage.sources = ParseImageSources(
                JsonHelper.TryGetValueByXPath(giftVmData, "giftImage.sources", null));
        }

        /// <summary>
        /// 解析 ViewModel 圖片 sources 陣列，並將協定相對網址 (//...) 補齊為 https:
        /// </summary>
        private List<ImageSource> ParseImageSources(dynamic sourcesData)
        {
            List<ImageSource> ret = new List<ImageSource>();
            if (sourcesData == null)
            {
                return ret;
            }

            for (int i = 0; i < sourcesData.Count; i++)
            {
                string url = Convert.ToString(JsonHelper.TryGetValue(sourcesData[i], "url", ""));
                if (url.StartsWith("//"))
                {
                    url = "https:" + url;
                }

                ImageSource src = new ImageSource();
                src.url = url;
                src.width = Convert.ToInt32(JsonHelper.TryGetValue(sourcesData[i], "width", 0));
                src.height = Convert.ToInt32(JsonHelper.TryGetValue(sourcesData[i], "height", 0));
                ret.Add(src);
            }

            return ret;
        }

        /// <summary>
        /// 記錄未識別的 action 或 renderer key，便於日後發現新類型
        /// </summary>
        private void LogUnknownKey(string category, string key)
        {
            Debug.WriteLine(String.Format("[ParseComment] 未識別的 {0}: {1}", category, key));
#if DEBUG
            WriteLiveChatJsonLog(JsonConvert.SerializeObject(new { category = category, key = key }), "unknown");
#endif
        }

        /// <summary>
        /// 解析付費留言資訊
        /// </summary>
        /// <param name="liveChatPaidMessageRenderer">付費留言</param>
        /// <param name="paidMsgRd">json data.</param>
        private void ParsePaidMessage(LiveChatPaidMessageRenderer liveChatPaidMessageRenderer, dynamic paidMsgRd)
        {
            //解析留言內容
            ParseTextMessage(liveChatPaidMessageRenderer, paidMsgRd);

            //解析付費留言內容
            liveChatPaidMessageRenderer.purchaseAmountText.simpleText = Convert.ToString(JsonHelper.TryGetValueByXPath(paidMsgRd, "purchaseAmountText.simpleText", ""));
            liveChatPaidMessageRenderer.headerBackgroundColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "headerBackgroundColor", 0));
            liveChatPaidMessageRenderer.headerTextColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "headerTextColor", 0));
            liveChatPaidMessageRenderer.bodyBackgroundColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "bodyBackgroundColor", 0));
            liveChatPaidMessageRenderer.bodyTextColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "bodyTextColor", 0));
            liveChatPaidMessageRenderer.authorNameTextColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "authorNameTextColor", 0));
            liveChatPaidMessageRenderer.timestampColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidMsgRd, "timestampColor", 0));
        }

        /// <summary>
        /// 解析付費貼圖資訊
        /// </summary>
        /// <param name="liveChatPaidStickerRenderer">付費貼圖</param>
        /// <param name="paidStkRd">json data.</param>
        private void ParsePaidSticker(LiveChatPaidStickerRenderer liveChatPaidStickerRenderer, dynamic paidStkRd)
        {
            //解析留言內容
            ParseTextMessage(liveChatPaidStickerRenderer, paidStkRd);

            //解析付費貼圖內容
            liveChatPaidStickerRenderer.purchaseAmountText.simpleText = Convert.ToString(JsonHelper.TryGetValueByXPath(paidStkRd, "purchaseAmountText.simpleText", ""));
            liveChatPaidStickerRenderer.backgroundColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidStkRd, "backgroundColor", 0));
            liveChatPaidStickerRenderer.moneyChipBackgroundColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidStkRd, "moneyChipBackgroundColor", 0));
            liveChatPaidStickerRenderer.moneyChipTextColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidStkRd, "moneyChipTextColor", 0));
            liveChatPaidStickerRenderer.authorNameTextColor = Convert.ToInt64(JsonHelper.TryGetValueByXPath(paidStkRd, "authorNameTextColor", 0));
            liveChatPaidStickerRenderer.stickerDisplayWidth = Convert.ToInt32(JsonHelper.TryGetValueByXPath(paidStkRd, "stickerDisplayWidth", 0));
            liveChatPaidStickerRenderer.stickerDisplayHeight = Convert.ToInt32(JsonHelper.TryGetValueByXPath(paidStkRd, "stickerDisplayHeight", 0));

            //解析貼圖內容
            dynamic sticker_data = JsonHelper.TryGetValueByXPath(paidStkRd, "sticker");
            if (sticker_data != null)
            {
                liveChatPaidStickerRenderer.sticker = ParseSticker(sticker_data);
            }
        }

        /// <summary>
        /// 解析贈禮會員資訊
        /// </summary>
        /// <param name="liveChatSponsorshipsHeaderRenderer">贈禮會員</param>
        /// <param name="sponsorshipsHedRd">json data.</param>
        private void ParseHeader(LiveChatSponsorshipsHeaderRenderer liveChatSponsorshipsHeaderRenderer, dynamic sponsorshipsHedRd)
        {
            liveChatSponsorshipsHeaderRenderer.authorName.simpleText = Convert.ToString(JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "authorName.simpleText", ""));
            liveChatSponsorshipsHeaderRenderer.authorPhoto.thumbnails = ParseAuthorPhotoThumb(JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "authorPhoto.thumbnails", null));
            liveChatSponsorshipsHeaderRenderer.contextMenuAccessibility.accessibilityData.label = Convert.ToString(JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "contextMenuAccessibility.accessibilityData.label", ""));

            //解析會員贈禮內容
            dynamic runs = JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "primaryText.runs");
            if (runs != null)
            {
                for (int i = 0; i < runs.Count; i++)
                {
                    dynamic run = runs[i];
                    Runs r = new Runs();

                    //解析一般文字元素
                    string text = ParseText(run);
                    if (text != "")
                    {
                        r.text = text;
                        liveChatSponsorshipsHeaderRenderer.primaryText.runs.Add(r);
                    }

                    //解析Emoji元素
                    Emoji emj = ParseEmoji(run);
                    if (emj != null)
                    {
                        r.emoji = emj;
                        liveChatSponsorshipsHeaderRenderer.primaryText.runs.Add(r);
                    }
                }
            }
            else
            {
                liveChatSponsorshipsHeaderRenderer.primaryText.simpleText = "";
            }

            var authorBadges = JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "authorBadges", null);
            if (authorBadges != null)
            {
                //留言者可能擁有多個徽章 (EX:管理員、會員)
                for (int i = 0; i < authorBadges.Count; i++)
                {
                    AuthorBadge badge = new AuthorBadge();
                    badge.tooltip = Convert.ToString(JsonHelper.TryGetValueByXPath(authorBadges[i], "liveChatAuthorBadgeRenderer.tooltip"));
                    liveChatSponsorshipsHeaderRenderer.authorBadges.Add(badge);
                }
            }

            dynamic thumbsObj = JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "image.thumbnails");
            if (thumbsObj != null)
            {
                for (int i = 0; i < thumbsObj.Count; i++)
                {
                    Thumbnails thumbs = new Thumbnails();
                    thumbs.url = Convert.ToString(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.url"));
                    thumbs.width = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.width", 0));
                    thumbs.height = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.height", 0));

                    liveChatSponsorshipsHeaderRenderer.image.thumbnails.Add(thumbs);
                }
            }

            liveChatSponsorshipsHeaderRenderer.image.accessibility.accessibilityData.label = Convert.ToString(JsonHelper.TryGetValueByXPath(sponsorshipsHedRd, "image.accessibility.accessibilityData.label", ""));
        }

        /// <summary>
        /// 解析會員贈禮通知
        /// </summary>
        /// <param name="liveChatSponsorshipsGiftPurchaseAnnouncementRenderer">會員贈禮通知</param>
        /// <param name="giftPurchaseAcmRd">json data.</param>
        private void ParseGiftPurchaseAnnouncement(LiveChatSponsorshipsGiftPurchaseAnnouncementRenderer liveChatSponsorshipsGiftPurchaseAnnouncementRenderer, dynamic giftPurchaseAcmRd)
        {
            liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.id = Convert.ToString(JsonHelper.TryGetValueByXPath(giftPurchaseAcmRd, "id", ""));
            liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.timestampUsec = Convert.ToInt64(JsonHelper.TryGetValueByXPath(giftPurchaseAcmRd, "timestampUsec", 0));
            liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.authorExternalChannelId = Convert.ToString(JsonHelper.TryGetValueByXPath(giftPurchaseAcmRd, "authorExternalChannelId", ""));

            dynamic sponsorshipsHedRd = JsonHelper.TryGetValueByXPath(giftPurchaseAcmRd, "header.liveChatSponsorshipsHeaderRenderer", null);
            if (sponsorshipsHedRd != null)
            {
                ParseHeader(liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer, sponsorshipsHedRd);
            }
            else
            {
                liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer.authorName.simpleText = "";
                liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer.authorPhoto.thumbnails = null;
                liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer.primaryText.simpleText = "";
                liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer.authorBadges = null;
                liveChatSponsorshipsGiftPurchaseAnnouncementRenderer.header.liveChatSponsorshipsHeaderRenderer.contextMenuAccessibility.accessibilityData.label = "";
            }
        }

        /// <summary>
        /// 解析獲得會員贈禮通知
        /// </summary>
        /// <param name="liveChatSponsorshipsGiftRedemptionAnnouncementRenderer">獲得會員贈禮通知</param>
        /// <param name="giftRedemptionAcmRd">json data.</param>
        private void ParseGiftRedemptionAnnouncement(LiveChatSponsorshipsGiftRedemptionAnnouncementRenderer liveChatSponsorshipsGiftRedemptionAnnouncementRenderer, dynamic giftRedemptionAcmRd)
        {
            //解析留言內容
            ParseTextMessage(liveChatSponsorshipsGiftRedemptionAnnouncementRenderer, giftRedemptionAcmRd);
        }

        /// <summary>
        /// 解析會員訊息資訊
        /// </summary>
        /// <param name="liveChatMembershipItemRenderer">會員訊息</param>
        /// <param name="membershipMsgRd">json data.</param>
        private void ParseMembershipItem(LiveChatMembershipItemRenderer liveChatMembershipItemRenderer, dynamic membershipItmRd)
        {
            //解析留言內容
            ParseTextMessage(liveChatMembershipItemRenderer, membershipItmRd);

            //解析會員訊息內容 新會員有runs 其餘則為會員名稱
            dynamic subruns = JsonHelper.TryGetValueByXPath(membershipItmRd, "headerSubtext.runs");
            if (subruns != null)
            {
                string subText = "";
                for (int i = 0; i < subruns.Count; i++)
                {
                    dynamic run = subruns[i];
                    Runs r = new Runs();

                    //解析一般文字元素
                    string text = ParseText(run);
                    if (text != "")
                    {
                        r.text = text;
                        liveChatMembershipItemRenderer.headerSubtext.runs.Add(r);
                    }

                    //解析Emoji元素
                    Emoji emj = ParseEmoji(run);
                    if (emj != null)
                    {
                        r.emoji = emj;
                        liveChatMembershipItemRenderer.headerSubtext.runs.Add(r);
                    }
                }
                subText = FormatHeaderSubText(liveChatMembershipItemRenderer.headerSubtext);
                liveChatMembershipItemRenderer.headerSubtext.simpleText = subText;
                liveChatMembershipItemRenderer.headerPrimaryText.simpleText = "";
            }
            else
            {
                liveChatMembershipItemRenderer.headerSubtext.simpleText = Convert.ToString(JsonHelper.TryGetValueByXPath(membershipItmRd, "headerSubtext.simpleText", ""));
                //會員訊息包含自訂表情符號或空格時runs陣列會分割成多元素
                dynamic runs = JsonHelper.TryGetValueByXPath(membershipItmRd, "headerPrimaryText.runs");
                if (runs != null)
                {
                    string primaryText = "";
                    for (int i = 0; i < runs.Count; i++)
                    {
                        dynamic run = runs[i];
                        Runs r = new Runs();

                        //解析一般文字元素
                        string text = ParseText(run);
                        if (text != "")
                        {
                            r.text = text;
                            liveChatMembershipItemRenderer.headerPrimaryText.runs.Add(r);
                        }

                        //解析Emoji元素
                        Emoji emj = ParseEmoji(run);
                        if (emj != null)
                        {
                            r.emoji = emj;
                            liveChatMembershipItemRenderer.headerPrimaryText.runs.Add(r);
                        }
                    }
                    primaryText = FormatHeaderPrimaryText(liveChatMembershipItemRenderer.headerPrimaryText);
                    liveChatMembershipItemRenderer.headerPrimaryText.simpleText = primaryText;
                }
                else
                    liveChatMembershipItemRenderer.headerPrimaryText.simpleText = "";
            }
        }

        /// <summary>
        /// 解析留言內容
        /// </summary>
        /// <param name="liveChatTextMessageRenderer"></param>
        /// <param name="txtMsgRd">json data.</param>
        private void ParseTextMessage(LiveChatTextMessageRenderer liveChatTextMessageRenderer, dynamic txtMsgRd)
        {
            liveChatTextMessageRenderer.authorExternalChannelId = Convert.ToString(JsonHelper.TryGetValueByXPath(txtMsgRd, "authorExternalChannelId", ""));
            liveChatTextMessageRenderer.authorName.simpleText = Convert.ToString(JsonHelper.TryGetValueByXPath(txtMsgRd, "authorName.simpleText", ""));
            liveChatTextMessageRenderer.authorPhoto.thumbnails = ParseAuthorPhotoThumb(JsonHelper.TryGetValueByXPath(txtMsgRd, "authorPhoto.thumbnails", null));
            liveChatTextMessageRenderer.contextMenuAccessibility.accessibilityData.label = Convert.ToString(JsonHelper.TryGetValueByXPath(txtMsgRd, "contextMenuAccessibility.accessibilityData.label", ""));
            liveChatTextMessageRenderer.id = Convert.ToString(JsonHelper.TryGetValueByXPath(txtMsgRd, "id", ""));
            liveChatTextMessageRenderer.timestampUsec = Convert.ToInt64(JsonHelper.TryGetValueByXPath(txtMsgRd, "timestampUsec", 0));

            //留言包含自訂表情符號或空格時runs陣列會分割成多元素
            dynamic runs = JsonHelper.TryGetValueByXPath(txtMsgRd, "message.runs");
            if (runs != null)
            {
                for (int i = 0; i < runs.Count; i++)
                {
                    dynamic run = runs[i];
                    Runs r = new Runs();

                    //解析一般文字元素
                    string text = ParseText(run);
                    if (text != "")
                    {
                        r.text = text;
                        liveChatTextMessageRenderer.message.runs.Add(r);
                    }

                    //解析Emoji元素
                    Emoji emj = ParseEmoji(run);
                    if (emj != null)
                    {
                        r.emoji = emj;
                        liveChatTextMessageRenderer.message.runs.Add(r);
                    }
                }
            }
            else
                liveChatTextMessageRenderer.message.simpleText = "";

            var authorBadges = JsonHelper.TryGetValueByXPath(txtMsgRd, "authorBadges");
            if (authorBadges != null)
            {
                //留言者可能擁有多個徽章 (EX:管理員、會員)
                for (int i = 0; i < authorBadges.Count; i++)
                {
                    AuthorBadge badge = new AuthorBadge();
                    badge.tooltip = Convert.ToString(JsonHelper.TryGetValueByXPath(authorBadges[i], "liveChatAuthorBadgeRenderer.tooltip"));
                    liveChatTextMessageRenderer.authorBadges.Add(badge);
                }
            }
        }

        /// <summary>
        /// 解析留言者縮圖
        /// </summary>
        /// <param name="authorPhotoData">json data.</param>
        private List<Thumbnails> ParseAuthorPhotoThumb(dynamic authorPhotoData)
        {
            if (authorPhotoData == null)
            {
                return null;
            }

            List<Thumbnails> ret = new List<Thumbnails>();

            for (int i = 0; i < authorPhotoData.Count; i++)
            {
                Thumbnails thumb = new Thumbnails();
                thumb.url = JsonHelper.TryGetValue(authorPhotoData[i], "url", "");
                thumb.width = JsonHelper.TryGetValue(authorPhotoData[i], "width", "");
                thumb.height = JsonHelper.TryGetValue(authorPhotoData[i], "height", "");
                ret.Add(thumb);
            }

            return ret;
        }

        /// <summary>
        /// 解析一般文字元素
        /// </summary>
        /// <param name="run">json data</param>
        /// <returns>回傳留言文字。若json data內非一般文字則回傳空字串</returns>
        private string ParseText(dynamic run)
        {
            dynamic navigationObj = JsonHelper.TryGetValue(run, "navigationEndpoint");

            if (navigationObj != null)
            {
                return Convert.ToString(ParseNavigationEndpoint(navigationObj, run));
            }
            
            return Convert.ToString(JsonHelper.TryGetValueByXPath(run, "text", ""));
        }

        /// <summary>
        /// 解析被省略的連結
        /// </summary>
        /// <param name="run">json data</param>
        /// <returns>回傳留言文字。若json data內非一般文字則回傳空字串</returns>
        private string ParseYouTubeLink(string url)
        {
            string[] redirects = {"redirect", "https://www.youtube.com/redirect"};
            if (redirects.Any(prefix => url.StartsWith(prefix)))
            {
                NameValueCollection queryParameters = ParseQueryString(url);
                // 獲取 'q' 參數的值
                string qValue = queryParameters.Get("q") ?? string.Empty;
                return qValue;
            }
            else
            {
                if (url.StartsWith("//"))
                {
                    return "https:" + url;
                }
                else
                {
                    if (url.StartsWith("/"))
                    {
                        return "https://www.youtube.com" + url;
                    }
                    else
                    {
                        return url;
                    }
                }
            }
        }

        private static NameValueCollection ParseQueryString(string text)
        {
            NameValueCollection queryParameters = new NameValueCollection();
            string queryString = new Uri(text).Query;
            string[] pairs = queryString.Split(new char[] { '&', '?' });
            foreach (string pair in pairs)
            {
                string[] keyValue = pair.Split(new char[] { '=' }, 2);
                if (keyValue.Length == 2)
                {
                    string key = Uri.UnescapeDataString(keyValue[0]);
                    string value = Uri.UnescapeDataString(keyValue[1]);
                    queryParameters.Add(key, value);
                }
            }
            return queryParameters;
        }

        /// <summary>
        /// 解析被省略的連結
        /// </summary>
        /// <param name="run">json data</param>
        /// <returns>回傳留言文字。若json data內非一般文字則回傳空字串</returns>
        private string ParseNavigationEndpoint(dynamic navigationObj, dynamic run)
        {
            try
            {
                string redirect_url = JsonHelper.TryGetValueByXPath(navigationObj, "commandMetadata.webCommandMetadata.url", "");
                return Convert.ToString(ParseYouTubeLink(redirect_url));
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                return Convert.ToString(JsonHelper.TryGetValueByXPath(run, "text", ""));
            }
        }

        /// <summary>
        /// 解析Emoji元素
        /// </summary>
        /// <param name="run">json data</param>
        /// <returns>回傳留言的Emoji物件。若Json data內非Emoji則回傳null</returns>
        private Emoji ParseEmoji(dynamic run)
        {
            Emoji ret = new Emoji();
            dynamic emojiObj = JsonHelper.TryGetValue(run, "emoji");

            if (emojiObj == null)
                return null;

            ret.emojiId = Convert.ToString(JsonHelper.TryGetValue(emojiObj, "emojiId", ""));

            dynamic shortcuts = JsonHelper.TryGetValue(emojiObj, "shortcuts");
            if (shortcuts != null)
            {
                for (int i = 0; i < shortcuts.Count; i++)
                {
                    ret.shortcuts.Add(Convert.ToString(shortcuts[i]));
                }
            }

            dynamic searchTerms = JsonHelper.TryGetValue(emojiObj, "searchTerms");
            if (searchTerms != null)
            {
                for (int i = 0; i < searchTerms.Count; i++)
                {
                    ret.searchTerms.Add(Convert.ToString(searchTerms[i]));
                }
            }

            ret.isCustomEmoji = Convert.ToBoolean(JsonHelper.TryGetValue(emojiObj, "isCustomEmoji", false));

            dynamic thumbsObj = JsonHelper.TryGetValueByXPath(emojiObj, "image.thumbnails");
            if (thumbsObj != null)
            {
                for (int i = 0; i < thumbsObj.Count; i++)
                {
                    Thumbnails thumbs = new Thumbnails();
                    string emojiThumbUrl = Convert.ToString(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.url"));
                    thumbs.url = emojiThumbUrl.StartsWith("//") ? $"https:{emojiThumbUrl}" : emojiThumbUrl;
                    thumbs.width = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.width", 0));
                    thumbs.height = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.height", 0));

                    ret.image.thumbnails.Add(thumbs);
                }
            }

            ret.image.accessibility.accessibilityData.label = Convert.ToString(JsonHelper.TryGetValueByXPath(emojiObj, "image.accessibility.accessibilityData.label", ""));

            return ret;
        }

        /// <summary>
        /// 解析Sticker元素
        /// </summary>
        /// <param name="sticker_data">json data</param>
        /// <returns>回傳留言的Sticker物件。若Json data內非Sticker則回傳null</returns>
        private Sticker ParseSticker(dynamic sticker_data)
        {
            Sticker ret = new Sticker();
            dynamic thumbsObj = JsonHelper.TryGetValueByXPath(sticker_data, "thumbnails");
            if (thumbsObj != null)
            {
                for (int i = 0; i < thumbsObj.Count; i++)
                {
                    Thumbnails thumbs = new Thumbnails();
                    thumbs.url = $"https:{Convert.ToString(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.url"))}";
                    thumbs.width = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.width", 0));
                    thumbs.height = Convert.ToInt32(JsonHelper.TryGetValueByXPath(thumbsObj, $"{i.ToString()}.height", 0));

                    ret.thumbnails.Add(thumbs);
                }
            }

            ret.accessibility.accessibilityData.label = Convert.ToString(JsonHelper.TryGetValueByXPath(sticker_data, "accessibility.accessibilityData.label", "???"));

            return ret;
        }

        private string FormatHeaderSubText(HeaderSubtext headerSubtext)
        {
            string ret = "";
            for (int i = 0; i < headerSubtext.runs.Count; i++)
            {
                Runs r = headerSubtext.runs[i];
                ret += r.text;
                ret += FormatEmojiImage(r.emoji);
            }

            return ret;
        }

        private string FormatHeaderPrimaryText(HeaderPrimaryText headerPrimaryText)
        {
            string ret = "";
            for (int i = 0; i < headerPrimaryText.runs.Count; i++)
            {
                Runs r = headerPrimaryText.runs[i];
                ret += r.text;
                ret += FormatEmojiImage(r.emoji);
            }

            return ret;
        }

        private string FormatEmojiImage(Emoji emoji)
        {
            if (emoji == null)
            {
                return "";
            }

            string ret = "";
            if (emoji.isCustomEmoji)
            {
                Thumbnails thumb = emoji.image.thumbnails.ElementAtOrDefault(0);
                if (thumb != null)
                {
                    string url = thumb.url;
                    int w = thumb.width;
                    int h = thumb.height;

                    ret = $"[img source='{url}' width={w} height={h}]";
                }
            }
            else
            {
                ret = emoji.emojiId;
            }

            return ret;
        }

        #endregion Private Method

        #region Event

        public delegate void ErrorHandleMethod(CommentLoader sender, CommentLoaderErrorCode errCode, object obj);

        /// <summary>
        /// CommentLoader發生錯誤事件
        /// </summary>
        public event ErrorHandleMethod OnError;

        /// <summary>
        /// 發出錯誤事件
        /// </summary>
        /// <param name="errCode">錯誤碼</param>
        /// <param name="obj">附帶的錯誤資訊</param>
        private void RaiseError(CommentLoaderErrorCode errCode, object obj)
        {
            Debug.WriteLine(String.Format("[RaiseError] errCode:{0}, {1}", errCode.ToString(), obj));
            if (OnError != null)
            {
                OnError(this, errCode, obj);
            }
        }

        public delegate void CommentsReceiveMethod(CommentLoader sender, List<CommentData> lsComments);

        /// <summary>
        /// CommentLoader取得新留言事件
        /// </summary>
        public event CommentsReceiveMethod OnCommentsReceive;

        /// <summary>
        /// 發出收到留言事件
        /// </summary>
        /// <param name="lsComments">收到的留言資料列表</param>
        private void RaiseCommentsReceive(List<CommentData> lsComments)
        {
            if (OnCommentsReceive != null)
            {
                OnCommentsReceive(this, lsComments);
            }
        }

        public delegate void StatusChangedMethod(CommentLoader sender, CommentLoaderStatus status);

        /// <summary>
        /// CommentLoader執行時發生的各階段事件
        /// <para>GetComments狀態會持續發生</para>
        /// </summary>
        public event StatusChangedMethod OnStatusChanged;

        /// <summary>
        /// 發出執行階段狀態事件
        /// </summary>
        /// <param name="status">正在執行的狀態</param>
        private void RaiseStatusChanged(CommentLoaderStatus status)
        {
            this.Status = status;
            //Debug.WriteLine(String.Format("[OnStatusChanged] {0}", this.Status.ToString()));
            if (OnStatusChanged != null)
            {
                OnStatusChanged(this, status);
            }
        }

        #endregion Event
    }
}