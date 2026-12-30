// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

#pragma warning disable CS1591

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Internal.NuGet.Testing.SignedPackages.TestServer;
using NuGet.Common;

namespace Microsoft.Internal.NuGet.Testing.SignedPackages
{
    public sealed class SigningTestServer : ISigningTestServer, IDisposable
    {
        private readonly ConcurrentDictionary<string, IHttpResponder> _responders = new ConcurrentDictionary<string, IHttpResponder>();
        private readonly HttpListener _listener;
        private bool _isDisposed;

        public Uri Url { get; }

        private SigningTestServer(HttpListener listener, Uri url)
        {
            _listener = listener;
            Url = url;
        }

        public void Dispose()
        {
            if (!_isDisposed)
            {
                _listener.Stop();
                _listener.Abort();

                GC.SuppressFinalize(this);

                _isDisposed = true;
            }
        }

        public IDisposable RegisterResponder(IHttpResponder responder)
        {
            if (responder == null)
            {
                throw new ArgumentNullException(nameof(responder));
            }

            return new Responder(_responders, responder.Url.AbsolutePath, responder);
        }

        public static Task<SigningTestServer> CreateAsync()
        {
            if (RuntimeEnvironmentHelper.IsMacOSX)
            {
                return Task.FromResult(CreateForMacOS());
            }

            var portReserver = new PortReserver();

            return portReserver.ExecuteAsync(
                (port, token) =>
                {
                    var url = new Uri($"http://127.0.0.1:{port}/");
                    var httpListener = new HttpListener();

                    httpListener.IgnoreWriteExceptions = true;
                    httpListener.Prefixes.Add(url.OriginalString);
                    httpListener.Start();

                    return Task.FromResult(Start(httpListener, url, token));
                },
                CancellationToken.None);
        }

        // Starting in macOS 15.8 and 26.7, trustd skips AIA and OCSP fetches to IP address literals and to ports
        // other than 80 and 8080 (see https://github.com/dotnet/runtime/pull/139456). trustd on macOS 15 also
        // doesn't resolve *.localhost subdomains, so the URLs must use localhost on one of those ports. Only one
        // listener per machine can use each of those ports, so only one SigningTestServer can exist at a time.
        private static SigningTestServer CreateForMacOS()
        {
            const int AttemptsOnPort8080 = 5;
            Exception lastException = null;

            for (int attempt = 0; attempt <= AttemptsOnPort8080; ++attempt)
            {
                if (attempt > 0 && attempt < AttemptsOnPort8080)
                {
                    Thread.Sleep(100);
                }

                int port = attempt < AttemptsOnPort8080 ? 8080 : 80;
                var url = new Uri($"http://localhost:{port}/");
                var httpListener = new HttpListener();

                httpListener.IgnoreWriteExceptions = true;
                httpListener.Prefixes.Add(url.OriginalString);

                try
                {
                    httpListener.Start();
                }
                catch (Exception ex) when (ex is HttpListenerException || ex is SocketException)
                {
                    httpListener.Close();
                    lastException = ex;
                    continue;
                }

                return Start(httpListener, url, CancellationToken.None);
            }

            throw new InvalidOperationException(
                "SigningTestServer requires localhost port 8080 or 80 for macOS certificate retrieval. Ensure no other SigningTestServer or process is using them.",
                lastException);
        }

        private static SigningTestServer Start(HttpListener httpListener, Uri url, CancellationToken token)
        {
            var server = new SigningTestServer(httpListener, url);

            using (var taskStartedEvent = new ManualResetEventSlim())
            {
                Task.Factory.StartNew(() => server.HandleRequest(taskStartedEvent, token), token);

                taskStartedEvent.Wait(token);
            }

            return server;
        }

        private static string GetBaseAbsolutePath(Uri url)
        {
            var path = url.PathAndQuery;

            return path.Substring(0, path.IndexOf('/', 1) + 1);
        }

        private void HandleRequest(ManualResetEventSlim mutex, CancellationToken cancellationToken)
        {
            mutex.Set();

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var context = _listener.GetContext();
                    var path = GetBaseAbsolutePath(context.Request.Url);

                    IHttpResponder responder;

                    if (_responders.TryGetValue(path, out responder))
                    {
                        try
                        {
                            responder.Respond(context);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Unexpected exception in a {nameof(SigningTestServer)} HTTP responder:  {ex.ToString()}");
                        }
                    }
                    else
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (HttpListenerException ex)
                {
                    if (ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED ||
                        ex.ErrorCode == ErrorConstants.ERROR_INVALID_HANDLE ||
                        ex.ErrorCode == ErrorConstants.ERROR_INVALID_FUNCTION ||
                        RuntimeEnvironmentHelper.IsMono && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX ||
                        RuntimeEnvironmentHelper.IsLinux && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX ||
                        RuntimeEnvironmentHelper.IsMacOSX && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX)
                    {
                        return;
                    }

                    Console.WriteLine($"Unexpected error code:  {ex.ErrorCode}.  Exception:  {ex.ToString()}");

                    throw;
                }
            }
        }

        private sealed class Responder : IDisposable
        {
            private readonly ConcurrentDictionary<string, IHttpResponder> _responders;
            private readonly string _key;

            internal Responder(ConcurrentDictionary<string, IHttpResponder> responders, string key, IHttpResponder responder)
            {
                _responders = responders;
                _key = key;
                _responders[key] = responder;
            }

            public void Dispose()
            {
                _responders.TryRemove(_key, out IHttpResponder _);
            }
        }
    }
}
