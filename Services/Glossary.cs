using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Boo.Models;

namespace Boo.Services;

/// <summary>A glossary concept: what it is, where you've come across it and whether you already know it.</summary>
public sealed class Concept
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string Definition { get; set; } = "";
    /// <summary>The explanations where it appears, oldest to newest.</summary>
    public List<Explanation> SeenIn { get; } = [];
    public bool Known { get; set; }
    /// <summary>You've seen it in many explanations across several projects and never asked about it: maybe you already know it.</summary>
    public bool LooksKnown => !Known && SeenIn.Count >= 3 && SeenIn.Select(e => e.Project).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2
                              && SeenIn.All(e => e.Questions.Count == 0);
    public DateTimeOffset FirstSeen => SeenIn.Count == 0 ? DateTimeOffset.Now : SeenIn[0].CreatedAt;
    public IEnumerable<string> Projects => SeenIn.Select(e => e.Project).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Learning mode and personal glossary. BooSight recognises the technical concepts that appear in explanations
/// (Repository, CQRS, async/await, dependency injection…: its own catalogue plus the ones the AI adds) and builds from
/// them a glossary of what you've been learning in your projects. The ones you mark as «I know this» are told to the AI
/// so it doesn't explain them again; with learning mode, the AI explains each new concept in one sentence.
/// Saved in %LocalAppData%\BooSight\glosario.json (only your data: what you know and the definitions the AI gave).
/// </summary>
public static class Glossary
{
    private sealed class Saved
    {
        public List<string> Known { get; set; } = [];
        public Dictionary<string, string[]> FromAi { get; set; } = []; // key → [name, definition]
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string? _file;
    private static Saved _saved = new();
    private static readonly object Gate = new();

    public static event Action? Changed;

    public static void Init(string dataDirectory)
    {
        _file = Path.Combine(dataDirectory, "glosario.json");
        try { if (File.Exists(_file)) _saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file), Json) ?? new(); }
        catch (JsonException) { _saved = new(); }
    }

    private static void Save()
    {
        if (_file is null) return;
        lock (Gate)
        {
            try { File.WriteAllText(_file, JsonSerializer.Serialize(_saved, Json)); }
            catch (IOException) { }
        }
        Changed?.Invoke();
    }

    public static void SetKnown(string key, bool known)
    {
        lock (Gate)
        {
            _saved.Known.RemoveAll(k => k == key);
            if (known) _saved.Known.Add(key);
        }
        Save();
    }

    /// <summary>Saves the concepts the AI sent with an explanation («Name: one-sentence definition»).</summary>
    public static void Learn(Explanation e)
    {
        if (e.Concepts.Count == 0) return;
        bool changed = false;
        lock (Gate)
        {
            foreach (var raw in e.Concepts)
            {
                var parts = raw.Split(':', 2);
                var name = parts[0].Trim();
                if (name.Length is < 2 or > 60) continue;
                var def = parts.Length > 1 ? parts[1].Trim() : "";
                var key = Catalog.FirstOrDefault(c => c.Matches(name))?.Key ?? KeyOf(name);
                if (Catalog.Any(c => c.Key == key) && def.Length == 0) continue; // already has a definition
                if (_saved.FromAi.TryGetValue(key, out var old) && old[1].Length >= def.Length) continue;
                _saved.FromAi[key] = [name, def];
                changed = true;
            }
        }
        if (changed) Save();
    }

    /// <summary>The glossary built from your explanations: most recent first.</summary>
    public static List<Concept> Build(IEnumerable<Explanation> explanations)
    {
        Saved saved;
        lock (Gate) saved = new() { Known = [.. _saved.Known], FromAi = new(_saved.FromAi) };

        var byKey = new Dictionary<string, Concept>();
        Concept Get(string key, string name, string def) =>
            byKey.TryGetValue(key, out var c) ? c : byKey[key] = new Concept { Key = key, Name = name, Definition = def };

        foreach (var e in explanations.OrderBy(x => x.CreatedAt))
        {
            var text = string.Join("\n", e.Title, e.Context, e.Decision, e.Reasoning, e.Alternatives, e.Tradeoffs, e.CodeSnippet);
            foreach (var entry in Catalog)
                if (entry.Rx.IsMatch(text)) Add(Get(entry.Key, entry.Name, entry.Definition), e);
            foreach (var raw in e.Concepts)
            {
                var parts = raw.Split(':', 2);
                var name = parts[0].Trim();
                if (name.Length == 0) continue;
                var entry = Catalog.FirstOrDefault(c => c.Matches(name));
                var key = entry?.Key ?? KeyOf(name);
                var ai = saved.FromAi.GetValueOrDefault(key);
                var concept = Get(key, ai?[0] ?? name, ai?[1] ?? "");
                if (string.IsNullOrWhiteSpace(concept.Definition) && parts.Length > 1)
                    concept.Definition = parts[1].Trim();
                Add(concept, e);
            }
        }
        foreach (var c in byKey.Values)
        {
            c.Known = saved.Known.Contains(c.Key);
            if (c.Definition.Length == 0 && saved.FromAi.TryGetValue(c.Key, out var ai)) c.Definition = ai[1];
            if (string.IsNullOrWhiteSpace(c.Definition))
                c.Definition = Catalog.FirstOrDefault(entry => entry.Key == c.Key)?.Definition ?? "";
        }
        return [.. byKey.Values.OrderByDescending(c => c.SeenIn[^1].CreatedAt)];

        static void Add(Concept c, Explanation e) { if (!c.SeenIn.Contains(e)) c.SeenIn.Add(e); }
    }

    /// <summary>What the AI is told at the start of each task (get_rules). Empty if there's nothing to say.</summary>
    public static string ForAi(bool learningMode)
    {
        List<string> names;
        lock (Gate) // FromAi is written from the UI while AIs request rules from the server
            names = _saved.Known.Select(k => Catalog.FirstOrDefault(c => c.Key == k)?.Name ?? _saved.FromAi.GetValueOrDefault(k)?[0] ?? k)
                                .TakeLast(80).ToList(); // the most recent: the list travels with every session
        var knownLine = names.Count == 0 ? "" : Loc.F("Concepts the developer already knows (don't explain them): {0}.", string.Join(", ", names));
        if (!learningMode) return knownLine;
        return $"""
            LEARNING MODE: the developer is learning and wants to understand, not just copy.
            When a decision uses a technical concept (a pattern, a technique, a tool) that isn't in their list of known ones,
            explain it in one or two simple sentences inside `reasoning` and add it to `concepts` as "Name: one-sentence definition".
            {knownLine}
            """.Trim();
    }

    private static string KeyOf(string name) =>
        Regex.Replace(Categories.RemoveAccents(name.ToLowerInvariant()), "[^a-z0-9]+", "-").Trim('-');

    // ───────────── Catalogue: concepts BooSight recognises by itself ─────────────

    private sealed record Entry(string Key, string Name, string Pattern, string Definition)
    {
        public Regex Rx { get; } = new(@"(?<![\p{L}\d])(?:" + Pattern + @")(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        public bool Matches(string name) => Rx.IsMatch(name);
    }

    private static readonly Entry[] Catalog =
    [
        new("repository", Loc.T("Repository"), @"repository|repositorio(?:s)? de datos|patr[oó]n repositorio", Loc.T("A class that hides how data is saved and read: the rest of the code asks “give me order 5” without knowing whether it comes from SQL, an API or memory.")),
        new("cqrs", "CQRS", @"cqrs", Loc.T("Separating the operations that read data from the ones that change it, each with its own model, so neither complicates the other.")),
        new("async-await", "async / await", @"async|await|as[ií]ncron[oa]s?", Loc.T("A way of waiting for something slow (the network, the disk) without blocking: the program keeps handling other things and comes back when the result is ready.")),
        new("di", Loc.T("Dependency injection"), @"inyecci[oó]n de dependencias|dependency injection|\bDI\b|inyectad[oa]s?|AddScoped|AddSingleton|AddTransient", Loc.T("Instead of a class creating what it needs, it gets it from outside. That way it can be swapped or tested without touching it.")),
        new("di-lifetimes", "Scoped / Singleton / Transient", @"scoped|singleton|transient", Loc.T("How long a registered object lives: singleton, one for the whole app; scoped, one per request; transient, a new one every time it's asked for.")),
        new("orm", "ORM", @"\borm\b|entity framework|ef core|dbcontext|prisma|hibernate|sequelize|typeorm", Loc.T("A library that translates between objects in code and database tables, so you don't write SQL by hand for every query.")),
        new("factory", Loc.T("Factory"), @"factory|factor[ií]a", Loc.T("An object whose job is to create other objects, so whoever uses them doesn't have to know how they're built.")),
        new("cache", Loc.T("Cache"), @"cach[eé]|memorycache|redis|memoiz", Loc.T("Keeping a result that was costly to get so you don't have to compute or request it again. The risk: it goes stale.")),
        new("cache-invalidation", Loc.T("Cache invalidation"), @"invalidar la cach[eé]|invalidaci[oó]n|expiraci[oó]n|AbsoluteExpiration|TTL|cache invalidation|invalidat|expiration", Loc.T("Deciding when cached data stops being valid and has to be requested again.")),
        new("index", Loc.T("Database index"), @"[ií]ndices? (?:en|sobre|por) (?:la |el )?(?:tabla|columna|campo|fecha)|[ií]ndice compuesto|[ií]ndice [uú]nico|create (?:unique )?index|hasindex|database index(?:es)?|(?:composite|unique) index|index(?:es)? on", Loc.T("A structure the database keeps to find rows fast without scanning the whole table, at the cost of slightly slower writes.")),
        new("transaction", Loc.T("Transaction"), @"transacci[oó]n|transaction|commit|rollback", Loc.T("A group of changes that are applied all or none: if something fails halfway, the database goes back to how it was.")),
        new("migration", Loc.T("Migration"), @"migraci[oó]n|migration", Loc.T("A file that describes a change to the database structure (a table, a column) so it's applied the same way in every environment.")),
        new("n-plus-1", Loc.T("N+1 problem"), @"n\s*\+\s*1", Loc.T("Running one query to fetch a list and then one more per item. With 100 items that's 101 queries instead of 1 or 2.")),
        new("rest", Loc.T("REST API"), @"\brest\b|restful|endpoints?", Loc.T("A web API where each resource has its address and is used with the HTTP verbs: GET to read, POST to create, PUT/PATCH to change, DELETE to remove.")),
        new("jwt", "JWT", @"\bjwt\b|json web token|bearer", Loc.T("A signed token that proves who you are. The server checks it without storing sessions, but it can't be “revoked” before it expires.")),
        new("auth", Loc.T("Authentication and authorization"), @"autenticaci[oó]n|autorizaci[oó]n|authorize|roles?\b|permisos|authentication|authorization|authoriz", Loc.T("Authentication: checking who you are. Authorization: deciding what you can do once it's known who you are.")),
        new("cors", "CORS", @"\bcors\b", Loc.T("The browser rule that stops a website from calling an API on another domain unless that API explicitly allows it.")),
        new("xss", "XSS", @"\bxss\b|cross-site scripting|innerHTML", Loc.T("A website ending up running code a user slipped in (for example, when rendering their text with innerHTML without escaping it).")),
        new("sql-injection", Loc.T("SQL injection"), @"inyecci[oó]n sql|sql injection", Loc.T("Slipping SQL into a piece of data (a name, a search box) so the database runs it. Avoided with parameterized queries.")),
        new("secrets", Loc.T("Secrets out of the code"), @"api key|apikey|secret|user-secrets|variables? de entorno|key vault", Loc.T("Passwords and keys aren't written in the code or pushed to the repository: they're read from the environment's configuration or a secret store.")),
        new("hashing", Loc.T("Password hashing"), @"bcrypt|argon2|pbkdf2|hash de (?:la )?contrase[ñn]a|password hash(?:ing)?", Loc.T("Storing a fingerprint of the password instead of the password: you can check whether it matches, but not recover the original.")),
        new("validation", Loc.T("Input validation"), @"validaci[oó]n|validar|fluentvalidation|zod|data annotations|validation|validat", Loc.T("Checking that incoming data has the expected shape and values before using it, on the server even if the client already does it.")),
        new("dto", "DTO", @"\bdtos?\b|data transfer object", Loc.T("A simple object just for moving data between layers or over the network, without the logic or all the fields of the real entity.")),
        new("mapping", Loc.T("Object mapping"), @"automapper|mapster|mapear|mapeo|object mapping", Loc.T("Copying data from one object type to another (for example, from the entity to the DTO) automatically or with a function.")),
        new("middleware", Loc.T("Middleware"), @"middleware", Loc.T("A piece every request passes through before and after reaching your code: logging, authentication, errors, compression…")),
        new("solid", "SOLID", @"\bsolid\b|single responsibility|responsabilidad [uú]nica|open.closed|liskov", Loc.T("Five principles to keep object-oriented code easy to change: one responsibility per class, open to extension, etc.")),
        new("clean-architecture", Loc.T("Clean / layered architecture"), @"clean architecture|arquitectura limpia|hexagonal|onion|por capas|capa de dominio|layered architecture", Loc.T("Separating the core (the business rules) from the details (database, web, frameworks) so the details can change without breaking the core.")),
        new("mvvm", "MVVM", @"mvvm|viewmodel|observableproperty|inotifypropertychanged", Loc.T("Separating the screen (View) from its logic and state (ViewModel), which the view shows through data binding.")),
        new("events", Loc.T("Events and messaging"), @"event bus|mensajer[ií]a|rabbitmq|kafka|service bus|colas? de mensajes|pub/?sub|messaging|message (?:queue|broker)s?", Loc.T("Connecting parts of the system by sending messages instead of calling each other directly: the sender doesn't wait for the receiver.")),
        new("idempotency", Loc.T("Idempotency"), @"idempoten", Loc.T("Repeating the same operation gives the same result as doing it once. Key when a request can be retried.")),
        new("retry", Loc.T("Retries with backoff"), @"reintent|retry|backoff|polly", Loc.T("Trying again something that failed temporarily, waiting a little longer each time so as not to overwhelm the other side.")),
        new("concurrency", Loc.T("Race conditions"), @"concurrencia|race condition|condici[oó]n de carrera|thread-safe|hilo|lock\b|semaphore|concurrency|thread safety", Loc.T("When two things touch the same data at once and the result depends on which arrives first. Avoided with locks or with data that isn't shared.")),
        new("pagination", Loc.T("Pagination"), @"paginaci[oó]n|paginar|paginad[oa]|paginat", Loc.T("Returning a list in parts (20 at a time, for example) instead of all at once, so thousands of rows aren't loaded in one go.")),
        new("debounce", "Debounce / throttle", @"debounce|throttl", Loc.T("Waiting until something stops repeating (typing, moving the mouse) before reacting, or reacting at most every so often.")),
        new("state", Loc.T("Client-side state"), @"estado (?:global|del cliente)|redux|zustand|pinia|signals?|usestate|(?:global|client(?:-side)?) state", Loc.T("The data the interface remembers while you use it (what's in the cart, which tab is open) and how it's shared between components.")),
        new("ssr", Loc.T("Server-side rendering (SSR)"), @"\bssr\b|server-side rendering|renderizado en (?:el )?servidor|blazor server", Loc.T("Generating the HTML on the server instead of in the browser: the page arrives already drawn, better for the first load and SEO.")),
        new("responsive", Loc.T("Responsive design"), @"responsive|media quer", Loc.T("The same page adapting to screens of different sizes, from a phone to a big monitor.")),
        new("accessibility", Loc.T("Accessibility"), @"accesibilidad|a11y|aria-|lector de pantalla|contraste|accessibility", Loc.T("Making the application usable by everyone: with a keyboard, with a screen reader, with low vision.")),
        new("unit-tests", Loc.T("Unit tests"), @"tests? unitari|unit tests?|xunit|nunit|jest|vitest|pytest", Loc.T("Small automatic tests that check an isolated piece of the code and warn you if a change breaks it.")),
        new("mocking", Loc.T("Mocks / test doubles"), @"\bmocks?\b|moq|nsubstitute|stub|fake", Loc.T("Fake pieces that replace the real ones in a test (the database, an API) to test the code without depending on them.")),
        new("ci-cd", "CI/CD", @"ci/cd|integraci[oó]n continua|pipeline|github actions|azure devops|continuous (?:integration|delivery|deployment)", Loc.T("Automating build, test and deploy for every change, so it reaches production in a repeatable way with no manual steps.")),
        new("docker", Loc.T("Containers (Docker)"), @"docker|contenedor|container|kubernetes|k8s", Loc.T("Packaging an application with everything it needs so it works the same on any machine.")),
        new("env-config", Loc.T("Per-environment configuration"), @"appsettings|\.env\b|entorno de (?:desarrollo|producci[oó]n)|staging|environment (?:variables?|config)", Loc.T("The same application with different values in development, testing and production, without changing the code.")),
        new("logging", Loc.T("Logs and observability"), @"\blogs?\b|logging|serilog|telemetr|opentelemetry|observabilidad|observability", Loc.T("Leaving a trail of what the application does to understand what happened when something fails in production.")),
        new("feature-flags", Loc.T("Feature flags"), @"feature flags?|interruptor de funcionalidad", Loc.T("Switches to turn a feature on or off without deploying again.")),
        new("lazy-loading", Loc.T("Lazy loading"), @"lazy loading|lazy<|carga perezosa|bajo demanda|on demand", Loc.T("Not loading something until it's really needed, so the first thing is faster.")),
        new("immutability", Loc.T("Immutability"), @"inmutab|immutab|readonly|record\b", Loc.T("Data that isn't changed once created: to modify it you create a copy. Avoids surprises when several parts share it.")),
        new("fingerprinting", Loc.T("Browser fingerprinting"), @"fingerprint", Loc.T("Identifying a visitor by the features of their browser, without cookies or sign-in. Useful, but delicate for privacy.")),
    ];
}
