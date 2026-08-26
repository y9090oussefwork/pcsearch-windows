using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZVec.NET;

const int DocumentCount = 100_000;
const int QueryCount = 100;
string repositoryRoot = FindRepositoryRoot();
string temporary = Path.Combine(Path.GetTempPath(), "PCSearch.ZvecFtsBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
string sqlitePath = Path.Combine(temporary, "sqlite-fts.db");
string zvecPath = Path.Combine(temporary, "hybrid.zvec");

string Text(int index) => index % 2 == 0
    ? $"offline local search invoice benchmark token{index.ToString(CultureInfo.InvariantCulture)}"
    : $"بحث محلي دون اتصال فاتورة الكهرباء رمز{index.ToString(CultureInfo.InvariantCulture)}";
float[] Dense(int index) => index % 2 == 0 ? [1f, 0f, 0f, 0f] : [0f, 1f, 0f, 0f];

await using var sqlite = new SqliteConnection($"Data Source={sqlitePath}");
await sqlite.OpenAsync();
await using (SqliteCommand schema = sqlite.CreateCommand())
{
    schema.CommandText = "CREATE VIRTUAL TABLE documents USING fts5(body, tokenize='unicode61 remove_diacritics 2');";
    await schema.ExecuteNonQueryAsync();
}
var sqliteBuild = Stopwatch.StartNew();
await using (SqliteTransaction transaction = (SqliteTransaction)await sqlite.BeginTransactionAsync())
await using (SqliteCommand insert = sqlite.CreateCommand())
{
    insert.Transaction = transaction;
    insert.CommandText = "INSERT INTO documents(rowid, body) VALUES(@id, @body);";
    SqliteParameter id = insert.Parameters.Add("@id", SqliteType.Integer);
    SqliteParameter body = insert.Parameters.Add("@body", SqliteType.Text);
    for (int index = 0; index < DocumentCount; index++)
    {
        id.Value = index + 1;
        body.Value = Text(index);
        await insert.ExecuteNonQueryAsync();
    }
    await transaction.CommitAsync();
}
sqliteBuild.Stop();

using var factory = new ZVecFactory();
factory.Initialize(new ZVecOptions { QueryThreads = 2 });
var zvecSchema = new ZVecCollectionSchema
{
    Name = "pcsearch_fts_hybrid_benchmark",
    Vectors =
    [
        new ZVecVectorSchema
        {
            Name = "body", DataType = ZVecDataType.String, Dimension = 0,
            IndexParam = new ZVecFtsIndexParam
            {
                Tokenizer = ZVecFtsTokenizer.Standard,
                Filters = [ZVecFtsTokenFilter.Lowercase],
            },
        },
        new ZVecVectorSchema
        {
            Name = "embedding", DataType = ZVecDataType.VectorFp32, Dimension = 4,
            IndexParam = new ZVecHnswIndexParam { MetricType = ZVecMetricType.Cosine, M = 16, EfConstruction = 100 },
        },
    ],
};
using IZvecCollection zvec = factory.CreateAndOpen(zvecPath, zvecSchema);
var zvecBuild = Stopwatch.StartNew();
for (int offset = 0; offset < DocumentCount; offset += 1_000)
{
    ZVecDoc[] batch = Enumerable.Range(offset, Math.Min(1_000, DocumentCount - offset)).Select(index => ZVecDoc.Create(
        (index + 1).ToString(CultureInfo.InvariantCulture),
        denseVectors: new Dictionary<string, ReadOnlyMemory<float>> { ["embedding"] = Dense(index) },
        fields: new Dictionary<string, object> { ["body"] = Text(index) })).ToArray();
    ZVecStatus status = zvec.Insert(batch);
    if (!status.IsSuccess) throw new InvalidOperationException($"Zvec FTS ingest failed: {status.Message}");
}
zvec.Optimize();
zvecBuild.Stop();

var sqliteLatencies = new List<double>(QueryCount);
var zvecLatencies = new List<double>(QueryCount);
var hybridLatencies = new List<double>(QueryCount);
int sqliteCorrect = 0, zvecCorrect = 0, hybridCorrect = 0;
for (int sample = 0; sample < QueryCount; sample++)
{
    int index = sample * 997 % DocumentCount;
    string token = index % 2 == 0
        ? "token" + index.ToString(CultureInfo.InvariantCulture)
        : "رمز" + index.ToString(CultureInfo.InvariantCulture);

    await using SqliteCommand query = sqlite.CreateCommand();
    query.CommandText = "SELECT rowid FROM documents WHERE documents MATCH @query LIMIT 10;";
    query.Parameters.AddWithValue("@query", token);
    Stopwatch timer = Stopwatch.StartNew();
    var sqliteIds = new List<long>();
    await using (SqliteDataReader reader = await query.ExecuteReaderAsync())
        while (await reader.ReadAsync()) sqliteIds.Add(reader.GetInt64(0));
    timer.Stop();
    sqliteLatencies.Add(timer.Elapsed.TotalMilliseconds);
    if (sqliteIds.Contains(index + 1L)) sqliteCorrect++;

    var ftsQuery = new ZVecQuery
    {
        FieldName = "body",
        Fts = new ZVecFtsQuery { QueryString = token, DefaultOperator = ZVecFtsDefaultOperator.And },
    };
    timer.Restart();
    IReadOnlyList<ZVecDoc> zvecResults = zvec.Query(ftsQuery, 10, includeVector: false);
    timer.Stop();
    zvecLatencies.Add(timer.Elapsed.TotalMilliseconds);
    if (zvecResults.Any(doc => doc.Id == (index + 1).ToString(CultureInfo.InvariantCulture))) zvecCorrect++;

    var vectorQuery = new ZVecQuery
    {
        FieldName = "embedding", Vector = Dense(index),
        QueryParams = new ZVecHnswQueryParams { EfSearch = 120 },
    };
    timer.Restart();
    IReadOnlyList<ZVecDoc> hybrid = zvec.Query([ftsQuery, vectorQuery], 10,
        reranker: new ZVecRrfReranker { TopN = 20, RankConstant = 60 }, includeVector: false);
    timer.Stop();
    hybridLatencies.Add(timer.Elapsed.TotalMilliseconds);
    if (hybrid.Any(doc => doc.Id == (index + 1).ToString(CultureInfo.InvariantCulture))) hybridCorrect++;
}

var result = new
{
    schema = "pcsearch-zvec-fts-benchmark-v1",
    measuredUtc = DateTime.UtcNow,
    documents = DocumentCount,
    bilingual = true,
    sqliteFts5 = new
    {
        buildSeconds = sqliteBuild.Elapsed.TotalSeconds,
        p50Milliseconds = Percentile(sqliteLatencies, 0.50),
        p95Milliseconds = Percentile(sqliteLatencies, 0.95),
        recallAt10 = sqliteCorrect / (double)QueryCount,
        diskBytes = new FileInfo(sqlitePath).Length,
    },
    zvecFts = new
    {
        buildSeconds = zvecBuild.Elapsed.TotalSeconds,
        p50Milliseconds = Percentile(zvecLatencies, 0.50),
        p95Milliseconds = Percentile(zvecLatencies, 0.95),
        recallAt10 = zvecCorrect / (double)QueryCount,
        diskBytes = Directory.EnumerateFiles(zvecPath, "*", SearchOption.AllDirectories).Sum(static path => new FileInfo(path).Length),
    },
    zvecFtsDenseRrf = new
    {
        p50Milliseconds = Percentile(hybridLatencies, 0.50),
        p95Milliseconds = Percentile(hybridLatencies, 0.95),
        recallAt10 = hybridCorrect / (double)QueryCount,
    },
    decision = "Keep SQLite FTS5 authoritative; Zvec FTS/hybrid remains experimental.",
};
string output = Path.Combine(repositoryRoot, "artifacts", "benchmarks", "zvec-fts-hybrid-v1.1.json");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(output, json);
Console.WriteLine(json);

static string FindRepositoryRoot()
{
    DirectoryInfo? directory = new(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PCSearch.sln"))) directory = directory.Parent;
    return directory?.FullName ?? throw new DirectoryNotFoundException("PCSearch repository root was not found.");
}

static double Percentile(List<double> values, double percentile)
{
    values.Sort();
    return values[Math.Clamp((int)Math.Ceiling(values.Count * percentile) - 1, 0, values.Count - 1)];
}
