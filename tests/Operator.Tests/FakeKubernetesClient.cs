using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using k8s;
using k8s.Models;
using KubeOps.KubernetesClient;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Tests;

/// <summary>
/// An in-memory <see cref="IKubernetesClient"/>, the seam the operator already talks to the API
/// server through. Typed calls (get, list, create, status update, watch) work against a store of
/// objects; calls the operator makes through <see cref="ApiClient"/> (pod delete, claim patch,
/// cluster-wide Singleton list) go through a real <see cref="Kubernetes"/> client whose HTTP
/// handler is faked, so status-code handling is exercised exactly as KubernetesClient reports it.
/// Faults are injected per operation ("Get V1Pod", "UpdateStatus V1Singleton", ...).
/// </summary>
internal sealed class FakeKubernetesClient : IKubernetesClient
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Type Type, string? Namespace, string Name), object> _objects = [];
    private readonly List<(string Operation, Func<Exception> Error, int Remaining)> _faults = [];
    private readonly List<(string Operation, Func<Exception> Error, int Remaining)> _faultsAfterCommit = [];
    private readonly List<string> _calls = [];
    private readonly List<StatusWrite> _statusWrites = [];
    private readonly Queue<WatchScript> _watchScripts = new();
    private readonly Channel<string?> _watchCalls = Channel.CreateUnbounded<string?>();
    private int _created;

    public FakeKubernetesClient()
    {
        Http = new FakeHttpHandler { Serve = c => ServePodList(c) ?? ServeSingletonList(c) };
        ApiClient = new Kubernetes(new KubernetesClientConfiguration { Host = "http://api.test" }, Http);
    }

    /// <summary>The HTTP layer behind <see cref="ApiClient"/>.</summary>
    public FakeHttpHandler Http { get; }

    public IKubernetes ApiClient { get; }

    public Uri BaseUri => new("http://api.test");

    /// <summary>Every typed call, e.g. "Create V1Pod", in order.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Every status update attempt (including failed ones), with the status sent.</summary>
    public IReadOnlyList<StatusWrite> StatusWrites
    {
        get
        {
            lock (_gate)
            {
                return [.. _statusWrites];
            }
        }
    }

    // ---- Store and faults --------------------------------------------------------------------

    public void Put<T>(T entity)
        where T : IKubernetesObject<V1ObjectMeta>
    {
        lock (_gate)
        {
            _objects[(typeof(T), entity.Namespace(), entity.Name())] = entity;
        }
    }

    public T? Stored<T>(string name, string? @namespace)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        lock (_gate)
        {
            return _objects.TryGetValue((typeof(T), @namespace, name), out var o) ? (T)o : null;
        }
    }

    public void Remove<T>(string name, string? @namespace)
        where T : IKubernetesObject<V1ObjectMeta>
    {
        lock (_gate)
        {
            _objects.Remove((typeof(T), @namespace, name));
        }
    }

    /// <summary>Makes the next <paramref name="times"/> calls of <paramref name="operation"/> throw.</summary>
    public void Fail(string operation, Func<Exception> error, int times = int.MaxValue)
    {
        lock (_gate)
        {
            _faults.Add((operation, error, times));
        }
    }

    public void Fail(string operation, HttpStatusCode code, int times = int.MaxValue) =>
        Fail(operation, () => Api.Error(code), times);

    /// <summary>
    /// Makes the next <paramref name="times"/> status updates take effect and then throw, as when the
    /// API server commits a write but the response never reaches the client (a timeout).
    /// </summary>
    public void FailAfterCommit(string operation, Func<Exception> error, int times = int.MaxValue)
    {
        lock (_gate)
        {
            _faultsAfterCommit.Add((operation, error, times));
        }
    }

    /// <summary>
    /// When true, status updates behave like the API server's optimistic concurrency: one carrying a
    /// resourceVersion other than the stored one fails with 409, and a successful one stores a copy
    /// with the next resourceVersion (the caller's object keeps the old one, as with the real client).
    /// </summary>
    public bool CheckResourceVersions { get; set; }

    /// <summary>Runs inside each status update before it takes effect, as if the request were in flight.</summary>
    public Action? DuringStatusWrite { get; set; }

    private void Enter(string operation)
    {
        lock (_gate)
        {
            _calls.Add(operation);
        }

        ThrowIfFaulted(_faults, operation);
    }

    private void ThrowIfFaulted(List<(string Operation, Func<Exception> Error, int Remaining)> faults, string operation)
    {
        Exception? error = null;
        lock (_gate)
        {
            var i = faults.FindIndex(f => f.Operation == operation && f.Remaining > 0);
            if (i >= 0)
            {
                var f = faults[i];
                faults[i] = f with { Remaining = f.Remaining - 1 };
                error = f.Error();
            }
        }

        if (error is not null)
        {
            throw error;
        }
    }

    /// <summary>
    /// Every page request of the pod list that reached the HTTP layer (including those a test's
    /// <see cref="FakeHttpHandler.Respond"/> answered), as (continue token or null, limit), in order.
    /// </summary>
    public IReadOnlyList<(string? Continue, int? Limit)> PodListPages =>
        [.. Http.Calls.Select(PodListRequest).OfType<(string Namespace, System.Collections.Specialized.NameValueCollection Query)>()
            .Select(r => (r.Query["continue"], int.TryParse(r.Query["limit"], out var l) ? (int?)l : null))];

    /// <summary>The namespace and query of a pod list request (GET /api/v1/namespaces/{ns}/pods), or null for any other request.</summary>
    private static (string Namespace, System.Collections.Specialized.NameValueCollection Query)? PodListRequest(HttpCall call)
    {
        var uri = new Uri(new Uri("http://api.test"), call.PathAndQuery);
        return call.Method == HttpMethod.Get && uri.AbsolutePath.Trim('/').Split('/') is ["api", "v1", "namespaces", var ns, "pods"]
            ? (ns, System.Web.HttpUtility.ParseQueryString(uri.Query))
            : null;
    }

    /// <summary>
    /// When true, the pod list applies the limit to the namespace's pods before the field selector,
    /// so a page can come back short, or empty, while continue is still set. Today's API server
    /// refills a filtered page before answering, so it rarely does this, but the ListOptions.limit
    /// contract allows it ("fewer than the requested amount of items (up to zero items)"; clients
    /// must rely only on the presence of continue), and the operator must page by that contract.
    /// Off by default, so every page except the last holds exactly limit items.
    /// </summary>
    public bool PodListLimitBeforeFieldSelector { get; set; }

    /// <summary>
    /// The pod list the operator reads through <see cref="ApiClient"/>
    /// (GET /api/v1/namespaces/{ns}/pods), served from the store like the API server would: sorted
    /// by name, paged by limit and continue (the token is the offset; a limit of 0 or less means
    /// none), filtered by a status.phase field selector (before paging, or after it with
    /// <see cref="PodListLimitBeforeFieldSelector"/>). Recorded as the typed call "List V1Pod" per page, so faults injected with
    /// <see cref="Fail(string, Func{Exception}, int)"/> apply to it: an HttpOperationException
    /// becomes that HTTP response, anything else is thrown from the HTTP layer.
    /// </summary>
    private (HttpStatusCode Status, string Body)? ServePodList(HttpCall call)
    {
        if (PodListRequest(call) is not var (ns, query))
        {
            return null;
        }

        var token = query["continue"];
        // Like the API server, a limit of 0 (or less) means no limit.
        int? limit = int.TryParse(query["limit"], out var l) && l > 0 ? l : null;

        try
        {
            Enter("List V1Pod");
        }
        catch (k8s.Autorest.HttpOperationException e) when (e.Response is { } response)
        {
            return (response.StatusCode, response.Content);
        }

        var excluded = (query["fieldSelector"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(term => term.Split("!=", 2) is ["status.phase", var phase] ? phase : throw new NotSupportedException($"field selector {term}"))
            .ToHashSet(StringComparer.Ordinal);
        bool Selected(V1Pod p) => !excluded.Contains(p.Status?.Phase ?? string.Empty);
        List<V1Pod> pods;
        lock (_gate)
        {
            pods = [.. _objects
                .Where(e => e.Key.Type == typeof(V1Pod) && e.Key.Namespace == ns)
                .Select(e => Clone((V1Pod)e.Value))
                .Where(p => PodListLimitBeforeFieldSelector || Selected(p))
                .OrderBy(p => p.Name(), StringComparer.Ordinal)];
        }

        var offset = token is null ? 0 : int.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
        var chunk = pods.Skip(offset).Take(limit ?? int.MaxValue).ToList();
        var next = offset + chunk.Count < pods.Count ? (offset + chunk.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var page = PodListLimitBeforeFieldSelector ? chunk.Where(Selected).ToList() : chunk;
        var list = new V1PodList { ApiVersion = "v1", Kind = "PodList", Items = page, Metadata = new V1ListMeta { ContinueProperty = next } };
        return (HttpStatusCode.OK, KubernetesJson.Serialize(list));
    }

    /// <summary>
    /// Every page request of the cluster-wide Singleton list that reached the HTTP layer, as
    /// (continue token or null, limit), in order.
    /// </summary>
    public IReadOnlyList<(string? Continue, int? Limit)> SingletonListPages =>
        [.. Http.Calls.Select(SingletonListRequest).OfType<System.Collections.Specialized.NameValueCollection>()
            .Select(q => (q["continue"], int.TryParse(q["limit"], out var l) ? (int?)l : null))];

    /// <summary>The query of a cluster-wide Singleton list request (GET /apis/{group}/{version}/singletons), or null for any other request.</summary>
    private static System.Collections.Specialized.NameValueCollection? SingletonListRequest(HttpCall call)
    {
        var uri = new Uri(new Uri("http://api.test"), call.PathAndQuery);
        return call.Method == HttpMethod.Get
            && uri.AbsolutePath.Trim('/').Split('/') is ["apis", SingletonOperator.Core.SingletonConstants.Group, SingletonOperator.Core.SingletonConstants.Version, SingletonOperator.Core.SingletonConstants.Plural]
            ? System.Web.HttpUtility.ParseQueryString(uri.Query)
            : null;
    }

    /// <summary>
    /// The cluster-wide Singleton list the operator reads through <see cref="ApiClient"/>, served
    /// from the store sorted by namespace and name, paged by limit and continue (the token is the
    /// offset). Recorded as "List V1Singleton" per page, so injected faults apply to each page as for
    /// <see cref="ServePodList"/>.
    /// </summary>
    private (HttpStatusCode Status, string Body)? ServeSingletonList(HttpCall call)
    {
        if (SingletonListRequest(call) is not { } query)
        {
            return null;
        }

        try
        {
            Enter("List V1Singleton");
        }
        catch (k8s.Autorest.HttpOperationException e) when (e.Response is { } response)
        {
            return (response.StatusCode, response.Content);
        }

        // Like the API server, a limit of 0 (or less) means no limit.
        int? limit = int.TryParse(query["limit"], out var l) && l > 0 ? l : null;
        List<V1Singleton> all;
        lock (_gate)
        {
            all = [.. _objects
                .Where(e => e.Key.Type == typeof(V1Singleton))
                .Select(e => Clone((V1Singleton)e.Value))
                .OrderBy(s => s.Namespace(), StringComparer.Ordinal)
                .ThenBy(s => s.Name(), StringComparer.Ordinal)];
        }

        var offset = query["continue"] is { } token ? int.Parse(token, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var page = all.Skip(offset).Take(limit ?? int.MaxValue).ToList();
        var next = offset + page.Count < all.Count ? (offset + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var list = new KubeOps.Abstractions.Entities.EntityList<V1Singleton>
        {
            ApiVersion = SingletonOperator.Core.SingletonConstants.ApiVersion,
            Kind = "SingletonList",
            Items = page,
            Metadata = new V1ListMeta { ContinueProperty = next },
        };
        return (HttpStatusCode.OK, KubernetesJson.Serialize(list));
    }

    private static T Clone<T>(T entity) => KubernetesJson.Deserialize<T>(KubernetesJson.Serialize(entity));

    // ---- IKubernetesClient --------------------------------------------------------------------

    public Task<TEntity?> GetAsync<TEntity>(string name, string? @namespace = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        Enter($"Get {typeof(TEntity).Name}");
        lock (_gate)
        {
            // A copy, like a real read: the caller's changes do not reach the store.
            return Task.FromResult(_objects.TryGetValue((typeof(TEntity), @namespace, name), out var o) ? Clone((TEntity)o) : default);
        }
    }

    public Task<IList<TEntity>> ListAsync<TEntity>(string? @namespace = null, string? labelSelector = null, string? fieldSelector = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        Enter($"List {typeof(TEntity).Name}");
        var (key, value) = labelSelector?.Split('=', 2) is [var k, var v] ? (k, v) : (labelSelector, null);
        lock (_gate)
        {
            IList<TEntity> items = [.. _objects
                .Where(e => e.Key.Type == typeof(TEntity) && (@namespace is null || e.Key.Namespace == @namespace))
                .Select(e => (TEntity)e.Value)
                .Where(o => key is null || (o.Metadata.Labels?.TryGetValue(key, out var l) == true && (value is null || l == value)))
                .Select(Clone)];
            return Task.FromResult(items);
        }
    }

    public Task<TEntity> CreateAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        Enter($"Create {typeof(TEntity).Name}");
        // Like the API server: a created object gets a UID and a creation time.
        entity.Metadata.Uid ??= $"uid-{Interlocked.Increment(ref _created)}";
        entity.Metadata.CreationTimestamp ??= new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        Put(entity);
        return Task.FromResult(entity);
    }

    public Task<TEntity> UpdateStatusAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        if (entity is V1Singleton s)
        {
            lock (_gate)
            {
                _statusWrites.Add(new StatusWrite(s.ResourceVersion(), s.Status is null ? null : Clone(s.Status)));
            }
        }

        var operation = $"UpdateStatus {typeof(TEntity).Name}";
        Enter(operation);

        // While the request is "in flight": a real client gives up once its token is cancelled.
        DuringStatusWrite?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        if (!CheckResourceVersions)
        {
            Put(entity);
            ThrowIfFaulted(_faultsAfterCommit, operation);
            return Task.FromResult(entity);
        }

        TEntity committed;
        lock (_gate)
        {
            var stored = _objects.TryGetValue((typeof(TEntity), entity.Namespace(), entity.Name()), out var o) ? (TEntity)o : default;
            if (stored is null)
            {
                throw Api.Error(HttpStatusCode.NotFound);
            }

            if (stored.ResourceVersion() != entity.ResourceVersion())
            {
                throw Api.Error(HttpStatusCode.Conflict, "the object has been modified; please apply your changes to the latest version and try again");
            }

            committed = Clone(entity);
            committed.Metadata.ResourceVersion = (long.Parse(stored.ResourceVersion(), System.Globalization.CultureInfo.InvariantCulture) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _objects[(typeof(TEntity), entity.Namespace(), entity.Name())] = committed;
        }

        ThrowIfFaulted(_faultsAfterCommit, operation);
        return Task.FromResult(Clone(committed));
    }

    /// <summary>Queues what the next watch connection returns. Once all are used, a watch stays open until cancelled.</summary>
    public void Script(WatchScript script)
    {
        lock (_gate)
        {
            _watchScripts.Enqueue(script);
        }
    }

    /// <summary>The resourceVersion the next watch connection asked to resume from (null: full replay).</summary>
    public async Task<string?> NextWatchAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await _watchCalls.Reader.ReadAsync(timeout.Token);
    }

    public IAsyncEnumerable<(WatchEventType Type, TEntity Entity)> WatchAsync<TEntity>(string? @namespace = null, string? resourceVersion = null, string? labelSelector = null, string? fieldSelector = null, bool? allowWatchBookmarks = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        Enter($"Watch {typeof(TEntity).Name}");
        WatchScript? script;
        lock (_gate)
        {
            _watchScripts.TryDequeue(out script);
        }

        _watchCalls.Writer.TryWrite(resourceVersion);
        return Run(script, cancellationToken);

        static async IAsyncEnumerable<(WatchEventType, TEntity)> Run(WatchScript? script, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (script is null)
            {
                await Task.Delay(Timeout.Infinite, ct);
                yield break;
            }

            foreach (var (type, resource) in script.Events)
            {
                // Like KubernetesClient: an ERROR event on the stream is thrown, never yielded.
                if (type is WatchEventType.Error)
                {
                    throw Api.WatchExpired();
                }

                yield return (type, resource is null ? default! : (TEntity)resource);
            }

            if (script.ThenThrow is { } error)
            {
                throw error;
            }
        }
    }

    public Task<string> GetCurrentNamespaceAsync(string downwardApiEnvName = "POD_NAMESPACE", CancellationToken cancellationToken = default) =>
        Task.FromResult("operator");

    public string GetCurrentNamespace(string downwardApiEnvName = "POD_NAMESPACE") => "operator";

    public Task DeleteAsync<TEntity>(string name, string? @namespace = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        // Recorded before failing, so a test that checks which calls were made sees it.
        Enter($"Delete {typeof(TEntity).Name}");
        throw new NotSupportedException("not used by the operator");
    }

    public Task<TEntity> PatchAsync<TEntity>(V1Patch patch, string name, string? @namespace = null, string? fieldManager = null, bool? force = null, string? fieldValidation = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        // Recorded before failing, so a test that checks which calls were made sees it.
        Enter($"Patch {typeof(TEntity).Name}");
        throw new NotSupportedException("not used by the operator");
    }

    // Used only by KubeOps' event publisher, which replaces an existing Event to bump its count.
    // Any other type fails, so operator code that starts replacing pods, claims or Singletons
    // (verbs the ClusterRole does not grant for them) fails a test instead of only a real cluster.
    public Task<TEntity> UpdateAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta>
    {
        // Recorded before failing, so a test that checks which calls were made sees it.
        Enter($"Update {typeof(TEntity).Name}");
        if (entity is not Corev1Event)
        {
            throw new NotSupportedException($"Update {typeof(TEntity).Name}: only Corev1Event is replaced by the operator");
        }

        Put(entity);
        return Task.FromResult(entity);
    }

    public Watcher<TEntity> Watch<TEntity>(Action<WatchEventType, TEntity> onEvent, Action<Exception>? onError = null, Action? onClose = null, string? @namespace = null, TimeSpan? timeout = null, bool? allowWatchBookmarks = null, string? resourceVersion = null, string? labelSelector = null, string? fieldSelector = null, CancellationToken cancellationToken = default)
        where TEntity : IKubernetesObject<V1ObjectMeta> => throw new NotSupportedException("not used by the operator");

    public void Dispose() => ApiClient.Dispose();
}

/// <summary>One status update attempt: the resourceVersion it carried and the status it sent.</summary>
internal sealed record StatusWrite(string? ResourceVersion, V1SingletonStatus? Status);

/// <summary>
/// What one watch connection returns: these events, then the end of the stream or an exception.
/// An <see cref="WatchEventType.Error"/> entry stands for the API server's ERROR event (410 Status) and is
/// thrown as <see cref="Api.WatchExpired"/> at that point, as KubernetesClient does.
/// </summary>
internal sealed record WatchScript(IReadOnlyList<(WatchEventType Type, IKubernetesObject<V1ObjectMeta>? Resource)> Events, Exception? ThenThrow = null);

/// <summary>One HTTP request made through <see cref="FakeKubernetesClient.ApiClient"/>.</summary>
internal sealed record HttpCall(HttpMethod Method, string PathAndQuery, string? Body);

/// <summary>
/// The API server behind <see cref="FakeKubernetesClient.ApiClient"/>: records requests and answers
/// them with 200 "{}" unless a test sets a responder.
/// </summary>
internal sealed class FakeHttpHandler : DelegatingHandler
{
    private readonly Lock _gate = new();
    private readonly List<HttpCall> _calls = [];

    /// <summary>Returns the status and body for a request, or null for <see cref="Serve"/>, then the default 200 "{}".</summary>
    public Func<HttpCall, (HttpStatusCode Status, string Body)?> Respond { get; set; } = _ => null;

    /// <summary>The fake API server's own answers (e.g. the pod list), consulted after <see cref="Respond"/>.</summary>
    public Func<HttpCall, (HttpStatusCode Status, string Body)?> Serve { get; init; } = _ => null;

    public IReadOnlyList<HttpCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>
    /// Runs before a request is answered; it may throw (a network error) or wait (an API server that
    /// does not answer). Null by default.
    /// </summary>
    public Func<HttpCall, CancellationToken, Task>? Intercept { get; set; }

    /// <summary>Answers every request whose method matches and whose path contains <paramref name="pathPart"/> with an error.</summary>
    public void Fail(HttpMethod method, string pathPart, HttpStatusCode code) =>
        Respond = c => c.Method == method && c.PathAndQuery.Contains(pathPart, StringComparison.Ordinal)
            ? (code, Api.StatusBody(code, $"injected HTTP {(int)code}"))
            : null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new HttpCall(request.Method, request.RequestUri!.PathAndQuery, body);
        lock (_gate)
        {
            _calls.Add(call);
        }

        if (Intercept is { } intercept)
        {
            await intercept(call, cancellationToken);
        }

        var (status, content) = Respond(call) ?? Serve(call) ?? (HttpStatusCode.OK, "{}");
        return new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(content, Encoding.UTF8, "application/json"),
        };
    }
}
