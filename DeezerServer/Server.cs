using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace DeezerServer
{
    internal class Server
    {
        private readonly HttpListener _listener;

        private readonly ConcurrentQueue<ServerRequest> _pendingRequests = new ConcurrentQueue<ServerRequest>();

        private readonly SemaphoreSlim _requestSignal = new SemaphoreSlim(0);

        private readonly SemaphoreSlim _parallelismLimiter = new SemaphoreSlim(4);

        private readonly List<Task> _processingTasks = new List<Task>();

        private readonly object _tasksSync = new object();

        private Task? _dispatcherTask;

        private readonly int _maxParallelRequests = 4;

        private volatile bool _running;
        private int _lastRequestId = 0;

        public Server(string prefix)
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add(prefix);
        }

        public async Task StartAsync()
        {
            _running = true;

            _listener.Start();

            _dispatcherTask = Task.Run(DispatcherLoopAsync);

            Logger.Info("Server sluša zahteve na http://localhost:5050/");
            Logger.Info($"Maksimalan broj paralelnih obrada: {_maxParallelRequests}");

            while (_running)
            {
                try
                {
                    HttpListenerContext context = await _listener.GetContextAsync();

                    HandleClientContext(context);
                }
                catch (HttpListenerException)
                {
                    if (_running)
                    {
                        Logger.Error("Greška u radu HttpListener-a.");
                    }
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Error("Greška u serveru: " + ex.Message);
                }
            }
        }

        public void Stop()
        {
            _running = false;

            if (_listener.IsListening)
            {
                _listener.Stop();
            }

            _listener.Close();

            _requestSignal.Release();
        }

        private void HandleClientContext(HttpListenerContext context)
        {
            string path = context.Request.Url?.AbsolutePath ?? "/";

            if (path == "/stats")
            {
                SendResponse(
                    context,
                    ServerStats.ToHtml(),
                    "text/html; charset=utf-8",
                    200
                );
                return;
            }

            if (path == "/")
            {
                string html = """
                    <html>
                    <body>
                        <h1>Deezer Server radi</h1>
                        <form action="/search" method="get">
                            <label>Pretraga:</label>
                            <input type="text" name="q" />
                            <button type="submit">Traži</button>
                        </form>
                        <p>Primer: <a href="/search?q=coldplay">/search?q=coldplay</a></p>
                        <p><a href="/stats">Statistika servera</a></p>
                    </body>
                    </html>
                    """;

                SendResponse(context, html, "text/html; charset=utf-8", 200);
                return;
            }

            if (path != "/search")
            {
                SendResponse(
                    context,
                    "<h1>404 - Ruta nije pronađena</h1>",
                    "text/html; charset=utf-8",
                    404
                );
                return;
            }

            ServerStats.SearchRequest();

            string? query = context.Request.QueryString["q"];

            if (string.IsNullOrWhiteSpace(query))
            {
                SendResponse(
                    context,
                    "<h1>400 - Nedostaje q parametar</h1><p>Primer: /search?q=coldplay</p>",
                    "text/html; charset=utf-8",
                    400
                );
                return;
            }

            ServerRequest request = new ServerRequest
            {
                Id = Interlocked.Increment(ref _lastRequestId),
                Query = query,
                CreatedAt = DateTime.Now,
                Context = context
            };

            AddToQueue(request);
        }

        private void AddToQueue(ServerRequest request)
        {
            _pendingRequests.Enqueue(request);

            Logger.Info(
                $"Request {request.Id} dodat u red. Query = {request.Query}. Trenutno u redu: {_pendingRequests.Count}"
            );

            _requestSignal.Release();
        }

        private async Task DispatcherLoopAsync()
        {
            Logger.Info("Dispatcher task je pokrenut.");

            while (_running || !_pendingRequests.IsEmpty)
            {
                await _requestSignal.WaitAsync();

                while (_pendingRequests.TryDequeue(out ServerRequest? request))
                {
                    await _parallelismLimiter.WaitAsync();

                    Task processingTask = Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessRequestAsync(request);
                        }
                        finally
                        {
                            _parallelismLimiter.Release();
                        }
                    });

                    lock (_tasksSync)
                    {
                        _processingTasks.Add(processingTask);
                    }

                    _ = processingTask.ContinueWith(task =>
                    {
                        lock (_tasksSync)
                        {
                            _processingTasks.Remove(processingTask);
                        }

                        if (task.Exception != null)
                        {
                            Logger.Error("Task za obradu zahteva se završio greškom: " + task.Exception.GetBaseException().Message);
                        }
                        else
                        {
                            Logger.Info($"Task za Request {request.Id} je završen kroz ContinueWith.");
                        }
                    });
                }
            }

            Logger.Info("Dispatcher task se zaustavlja.");
        }

        private async Task ProcessRequestAsync(ServerRequest request)
        {
            try
            {
                Logger.Info(
                    $"Task obrađuje Request {request.Id}. Query = {request.Query}"
                );

                var result = await DeezerService.SearchToHtmlAsync(request.Query, request.Id);

                await SendResponseAsync(
                    request.Context,
                    result.Html,
                    "text/html; charset=utf-8",
                    result.StatusCode
                );

                Logger.Info(
                    $"Task završio Request {request.Id}. Status = {result.StatusCode}"
                );
            }
            catch (Exception ex)
            {
                ServerStats.Error();

                Logger.Error(
                    $"Greška pri obradi Request {request.Id}: {ex.Message}"
                );

                string errorHtml = $"""
                    <html>
                    <body>
                        <h1>Greška prilikom obrade zahteva</h1>
                        <p>{WebUtility.HtmlEncode(ex.Message)}</p>
                    </body>
                    </html>
                    """;

                try
                {
                    await SendResponseAsync(
                        request.Context,
                        errorHtml,
                        "text/html; charset=utf-8",
                        500
                    );
                }
                catch
                {
                }
            }
        }

        private void SendResponse(
            HttpListenerContext context,
            string content,
            string contentType,
            int statusCode)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(content);

            context.Response.StatusCode = statusCode;
            context.Response.ContentType = contentType;
            context.Response.ContentLength64 = buffer.Length;

            context.Response.OutputStream.Write(buffer, 0, buffer.Length);
            context.Response.OutputStream.Close();
        }
        private async Task SendResponseAsync(
            HttpListenerContext context,
            string content,
            string contentType,
            int statusCode)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(content);

            context.Response.StatusCode = statusCode;
            context.Response.ContentType = contentType;
            context.Response.ContentLength64 = buffer.Length;

            await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);

            context.Response.OutputStream.Close();
        }
    }
}