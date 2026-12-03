using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using IwoBridge.Core.Sync;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Exchange.WebServices.Data;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace IwoBridge.Ews.Tests
{
    /// <summary>
    /// Переход на резервный адрес — на настоящем стеке EWS Managed API и HTTP, без сервера Exchange: основной адрес —
    /// закрытый порт (соединение отклоняется), резервный — местный поддельный EWS, отвечающий на GetFolder.
    /// Проверяется: недоступный основной → тот же запрос по резервному и дальше работа через него; ошибка входа на
    /// основном → на резервный не переходит (повтор с тем же паролем приблизил бы блокировку учётной записи);
    /// оба недоступны → ошибка наружу, адрес не меняется.
    /// </summary>
    public sealed class EwsFailoverTests
    {
        private const string GetFolderResponse =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">"
            + "<s:Header><h:ServerVersionInfo MajorVersion=\"8\" MinorVersion=\"1\" MajorBuildNumber=\"240\" MinorBuildNumber=\"6\" "
            + "xmlns:h=\"http://schemas.microsoft.com/exchange/services/2006/types\" /></s:Header>"
            + "<s:Body><m:GetFolderResponse xmlns:m=\"http://schemas.microsoft.com/exchange/services/2006/messages\" "
            + "xmlns:t=\"http://schemas.microsoft.com/exchange/services/2006/types\"><m:ResponseMessages>"
            + "<m:GetFolderResponseMessage ResponseClass=\"Success\"><m:ResponseCode>NoError</m:ResponseCode><m:Folders>"
            + "<t:CalendarFolder><t:FolderId Id=\"AAMkAD==\" ChangeKey=\"AgAAAA==\" /><t:TotalCount>7</t:TotalCount></t:CalendarFolder>"
            + "</m:Folders></m:GetFolderResponseMessage></m:ResponseMessages></m:GetFolderResponse></s:Body></s:Envelope>";

        [Fact]
        public async System.Threading.Tasks.Task PrimaryUnreachable_SameRequestGoesToAlternate_AndStaysThere()
        {
            using (var alternate = new FakeEws(200, GetFolderResponse))
            {
                var gateway = new EwsCalendarGateway(new[] { Service(ClosedPortUrl()), Service(alternate.Url) }, null);

                Assert.Equal(7, await gateway.CountItemsAsync(CancellationToken.None));
                Assert.Equal(1, gateway.ActiveEndpointIndex);

                Assert.Equal(7, await gateway.CountItemsAsync(CancellationToken.None));
                Assert.Equal(2, alternate.Requests);
                Assert.Equal(1, gateway.ActiveEndpointIndex);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task PrimaryRejectsLogin_NoFailover()
        {
            using (var primary = new FakeEws(401, string.Empty))
            using (var alternate = new FakeEws(200, GetFolderResponse))
            {
                var gateway = new EwsCalendarGateway(new[] { Service(primary.Url), Service(alternate.Url) }, null);

                Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => gateway.CountItemsAsync(CancellationToken.None));

                Assert.Equal(Core.Errors.OperationErrorKind.AuthenticationFailed, EwsTarget.Classify(ex));
                Assert.Equal(1, primary.Requests);
                Assert.Equal(0, alternate.Requests);
                Assert.Equal(0, gateway.ActiveEndpointIndex);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task BothUnreachable_ErrorSurfaces_ActiveUnchanged()
        {
            var gateway = new EwsCalendarGateway(new[] { Service(ClosedPortUrl()), Service(ClosedPortUrl()) }, null);

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => gateway.CountItemsAsync(CancellationToken.None));

            Assert.Equal(Core.Errors.OperationErrorKind.ConnectionReset, EwsTarget.Classify(ex));
            Assert.Equal(0, gateway.ActiveEndpointIndex);
        }

        [Fact]
        public async Task NamedPool_IdleCleanupClosesSocket_AndNextRequestReconnects()
        {
            using (var fake = new FakeEws(200, GetFolderResponse))
            {
                ExchangeService service = Service(fake.Url);
                service.WebProxy = new WebProxy(); // Локальный тест не использует системный прокси.
                service.ConnectionGroupName = "test-" + Guid.NewGuid().ToString("N");
                ServicePoint point = ServicePointManager.FindServicePoint(service.Url, service.WebProxy);
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var endpoint = new ActiveEndpoint(TimeSpan.FromMilliseconds(250),
                    () => closed.TrySetResult(point.CloseConnectionGroup(service.ConnectionGroupName)));
                var gateway = new EwsCalendarGateway(new EwsChannel(new[] { service }, null, endpoint),
                    new FolderId(WellKnownFolderName.Calendar));
                try
                {
                    Assert.Equal(7, await gateway.CountItemsAsync(CancellationToken.None));
                    Assert.Same(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(5000)));
                    Assert.True(await closed.Task);
                    Assert.Equal(7, await gateway.CountItemsAsync(CancellationToken.None));
                    Assert.Equal(2, fake.Requests);
                    Assert.Equal(2, fake.Connections);
                }
                finally
                {
                    endpoint.CloseWhenIdle(() => { });
                }
            }
        }

        [Fact]
        public async Task RecurrenceLoad_BatchStoreLimitIsNotAMissingItem()
        {
            const string response = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                + "<s:Header><h:ServerVersionInfo MajorVersion=\"8\" MinorVersion=\"1\" MajorBuildNumber=\"240\" MinorBuildNumber=\"6\" "
                + "xmlns:h=\"http://schemas.microsoft.com/exchange/services/2006/types\" /></s:Header>"
                + "<s:Body><m:GetItemResponse xmlns:m=\"http://schemas.microsoft.com/exchange/services/2006/messages\">"
                + "<m:ResponseMessages><m:GetItemResponseMessage ResponseClass=\"Error\">"
                + "<m:MessageText>Store limit</m:MessageText><m:ResponseCode>ErrorTooManyObjectsOpened</m:ResponseCode>"
                + "<m:DescriptiveLinkKey>0</m:DescriptiveLinkKey></m:GetItemResponseMessage></m:ResponseMessages></m:GetItemResponse></s:Body></s:Envelope>";
            using (var fake = new FakeEws(200, response))
            {
                ExchangeService service = Service(fake.Url);
                service.KeepAlive = false;
                var gateway = new EwsCalendarGateway(service, null);

                var exception = await Assert.ThrowsAsync<Mapping.EwsItemErrorException>(
                    () => gateway.LoadAsync(new[] { "AAMkAD==" }, CancellationToken.None));

                Assert.Equal(ServiceError.ErrorTooManyObjectsOpened, exception.ErrorCode);
                Assert.Equal(Core.Errors.OperationErrorKind.StoreResourceLimit, EwsTarget.Classify(exception));
                Assert.Equal(1, fake.Requests);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RichCopy_SendsFileAndRtf_InOrder_OrRollsBackOnlyTheNewItem(bool rejectBody)
        {
            const string newId = "AAMkNew==";
            const string oldId = "AAMkOld==";
            string itemXml = "<m:Items><t:CalendarItem><t:ItemId Id=\"" + newId
                + "\" ChangeKey=\"AgAAAA==\" /></t:CalendarItem></m:Items>";
            int bodyWrites = 0;
            using (var fake = new FakeEws(200, request =>
            {
                string operation = SoapOperation(request);
                switch (operation)
                {
                    case "CreateItem":
                    case "GetItem":
                        return Ok(operation, itemXml);
                    case "CreateAttachment":
                        return Ok(operation, "<m:Attachments><t:FileAttachment><t:AttachmentId Id=\"AAMkFile==\" RootItemId=\""
                            + newId + "\" RootItemChangeKey=\"AgAAAA==\" /></t:FileAttachment></m:Attachments>");
                    case "UpdateItem" when rejectBody && ++bodyWrites == 1:
                        return Reply(operation, "Error", "<m:MessageText>Store rejected save</m:MessageText>"
                            + "<m:ResponseCode>ErrorInternalServerError</m:ResponseCode><m:DescriptiveLinkKey>0</m:DescriptiveLinkKey>");
                    case "UpdateItem":
                        // ConflictResults входит в ответ начиная со схемы Exchange 2007 SP1.
                        return Ok(operation, itemXml + "<m:ConflictResults><t:Count>0</t:Count></m:ConflictResults>");
                    case "DeleteItem":
                        return Ok(operation, string.Empty);
                    default:
                        throw new InvalidOperationException("Unexpected synthetic SOAP operation: " + operation);
                }
            }))
            {
                byte[] bytes = { 1, 2, 3, 4, 5 };
                byte[] rtf = MapiRtf.FromRtf(Encoding.ASCII.GetBytes(@"{\rtf1\ansi {\b synthetic title} {\i synthetic body}}"));
                var files = new[] { new AttachmentContent("synthetic.png", bytes, "synthetic-cid") };
                DateTime start = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
                var item = new SourceItem("synthetic-source", "synthetic subject", "synthetic room", "synthetic body",
                    start, start.AddHours(1), rtfCompressed: rtf,
                    recurrence: rejectBody ? new RecurrenceRule(RecurrencePattern.Daily, 1, start.Date) : null,
                    attachments: new[] { new SyncAttachment(files[0].Name, bytes.Length) });
                var occurrences = new Dictionary<long, IReadOnlyList<AttachmentContent>>();
                ExchangeService service = Service(fake.Url);
                service.KeepAlive = false;
                var channel = new EwsChannel(new[] { service }, null);
                var folder = new FolderId(WellKnownFolderName.Calendar);
                var target = new EwsCopyTarget(channel, channel, folder, new EwsCalendarGateway(channel, folder), TimeZoneInfo.Utc);
                if (rejectBody)
                {
                    var ex = await Assert.ThrowsAsync<ServiceResponseException>(
                        () => target.UpdateAsync(oldId, item, files, start.Date, occurrences, CancellationToken.None));
                    Assert.Equal(ServiceError.ErrorInternalServerError, ex.ErrorCode);
                }
                else
                {
                    Assert.Empty(await target.CreateAsync(item, files, start.Date, occurrences, CancellationToken.None));
                }

                string[] requests = fake.RequestBodies;
                Assert.Equal(rejectBody
                        ? new[] { "CreateItem", "GetItem", "CreateAttachment", "GetItem", "UpdateItem", "DeleteItem" }
                        : new[] { "CreateItem", "GetItem", "CreateAttachment", "GetItem", "UpdateItem", "GetItem", "UpdateItem" },
                    requests.Select(SoapOperation));
                Assert.Contains("synthetic-cid", requests[2]);
                Assert.Contains(Convert.ToBase64String(bytes), requests[2]);
                Assert.Contains(Convert.ToBase64String(rtf), requests[4]);
                Assert.DoesNotContain(requests, request => request.Contains(oldId));
                Assert.Contains(rejectBody ? newId : item.ContentHash, requests.Last());
            }
        }

        private static string SoapOperation(string request) => XDocument.Parse(request).Descendants()
            .Single(element => element.Name.LocalName == "Body" && element.Name.NamespaceName == "http://schemas.xmlsoap.org/soap/envelope/")
            .Elements().Single().Name.LocalName;

        private static string Ok(string operation, string payload) => Reply(operation, "Success", "<m:ResponseCode>NoError</m:ResponseCode>" + payload);

        private static string Reply(string operation, string result, string payload) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" "
            + "xmlns:t=\"http://schemas.microsoft.com/exchange/services/2006/types\" xmlns:m=\"http://schemas.microsoft.com/exchange/services/2006/messages\">"
            + "<s:Header><t:ServerVersionInfo MajorVersion=\"8\" MinorVersion=\"2\" MajorBuildNumber=\"176\" MinorBuildNumber=\"2\" /></s:Header>"
            + "<s:Body><m:" + operation + "Response><m:ResponseMessages><m:" + operation + "ResponseMessage ResponseClass=\""
            + result + "\">" + payload + "</m:" + operation + "ResponseMessage></m:ResponseMessages></m:" + operation + "Response></s:Body></s:Envelope>";

        [Fact]
        public void NoServices_Rejected()
        {
            Assert.Throws<ArgumentException>(() => new EwsCalendarGateway(Array.Empty<ExchangeService>(), null));
        }

        private static ExchangeService Service(Uri url) => new ExchangeService(ExchangeVersion.Exchange2007_SP1, TimeZoneInfo.Utc)
        {
            Url = url,
            Credentials = new WebCredentials("user", "secret", "EXAMPLE"),
            Timeout = 10000,
        };

        /// <summary>Порт, на котором никто не слушает: соединение отклоняется сразу (как недоступный адрес).</summary>
        private static Uri ClosedPortUrl()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return new Uri("http://127.0.0.1:" + port + "/EWS/Exchange.asmx");
        }

        /// <summary>
        /// Поддельный EWS на местном порту: на каждый запрос — заданный код и тело. HTTP без TLS: здесь проверяется
        /// переход между адресами, а не сертификаты (их проверяют тесты валидатора).
        /// </summary>
        private sealed class FakeEws : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly int _status;
            private readonly Func<string, string> _replyTo;
            private readonly ConcurrentQueue<string> _requestBodies = new ConcurrentQueue<string>();
            private readonly Task _loop;
            private int _requests;
            private int _connections;

            public FakeEws(int status, string body) : this(status, _ => body)
            {
            }

            public FakeEws(int status, Func<string, string> replyTo)
            {
                _status = status;
                _replyTo = replyTo;
                _listener.Start();
                Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/EWS/Exchange.asmx");
                _loop = Task.Run(ServeAsync);
            }

            public Uri Url { get; }

            public int Requests => Volatile.Read(ref _requests);

            public int Connections => Volatile.Read(ref _connections);

            public string[] RequestBodies => _requestBodies.ToArray();

            public void Dispose()
            {
                _listener.Stop();
                try
                {
                    _loop.Wait(TimeSpan.FromSeconds(5));
                }
                catch (AggregateException)
                {
                    // Остановка слушателя обрывает ожидание соединения — это и есть выход из цикла.
                }
            }

            private async Task ServeAsync()
            {
                while (true)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException || ex is InvalidOperationException)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _connections);
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    {
                        // Соединение keep-alive: на нём может прийти несколько запросов подряд.
                        while (await HandleRequestAsync(stream).ConfigureAwait(false))
                        {
                        }
                    }
                }
            }

            private async Task<bool> HandleRequestAsync(NetworkStream stream)
            {
                string? headers = await ReadHeadersAsync(stream).ConfigureAwait(false);
                if (headers is null)
                {
                    return false;
                }

                if (headers.IndexOf("Expect: 100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    byte[] proceed = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                    await stream.WriteAsync(proceed, 0, proceed.Length).ConfigureAwait(false);
                }

                var payload = new byte[ContentLength(headers)];
                for (int read = 0; read < payload.Length;)
                {
                    int n = await stream.ReadAsync(payload, read, payload.Length - read).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return false;
                    }

                    read += n;
                }

                string request = Encoding.UTF8.GetString(payload);
                _requestBodies.Enqueue(request);
                Interlocked.Increment(ref _requests);
                byte[] body = Encoding.UTF8.GetBytes(_replyTo(request));
                string reason = _status == 200 ? "OK" : "Unauthorized";
                byte[] head = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 " + _status + " " + reason + "\r\nContent-Type: text/xml; charset=utf-8\r\nContent-Length: "
                    + body.Length + "\r\n\r\n");
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                return true;
            }

            private static async Task<string?> ReadHeadersAsync(NetworkStream stream)
            {
                var text = new StringBuilder();
                var one = new byte[1];
                while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    int n;
                    try
                    {
                        n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        return null;
                    }

                    if (n == 0)
                    {
                        return null;
                    }

                    text.Append((char)one[0]);
                }

                return text.ToString();
            }

            private static int ContentLength(string headers)
            {
                foreach (string line in headers.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        return int.Parse(line.Substring("Content-Length:".Length).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                return 0;
            }
        }
    }
}
