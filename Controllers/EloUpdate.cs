using Dapper;
using System.Data.SqlClient;

namespace plato18api.Core.Learning;

public sealed class EloKtService
{
    private readonly double _kBase;
    private readonly double _parentPropagate; // e.g., 0.25 to prereqs

    public EloKtService(double kBase = 48, double parentPropagate = 0.25)
    {
        _kBase = kBase; _parentPropagate = parentPropagate;
    }

    public async Task UpdateFromQuizAsync(
        Guid userId, Guid conceptId, double itemDifficulty, double outcome01)
    {
        var connectionString = "Server=tcp:plato-ai.database.windows.net,1433;Initial Catalog=plato-ai-db;Persist Security Info=False;User ID=GirinathR;Password=Giri123456@!;MultipleActiveResultSets=False;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;";

        using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var lc = await connection.QueryFirstOrDefaultAsync<LcRow>(
            "SELECT mean, stdev, evidence FROM learner_concept WHERE user_id=@u AND concept_id=@c",
            new { u = userId, c = conceptId });

        double mean = lc?.mean ?? 1000;
        double stdev = lc?.stdev ?? 350;
        int evidence = lc?.evidence ?? 0;

        double p = 1.0 / (1.0 + Math.Pow(10.0, (itemDifficulty - mean) / 400.0));
        double k = _kBase / Math.Sqrt(evidence + 1.0);
        double delta = k * (outcome01 - p);

        mean += delta;
        stdev = UpdateUncertainty(stdev, outcome01, p);
        evidence++;

        await UpsertLearnerConcept(connection, userId, conceptId, mean, stdev, evidence);

        // propagate to parents
        var parents = await connection.QueryAsync<Guid>(
            "WITH RECURSIVE p AS (SELECT parent_id FROM concepts WHERE id=@c " +
            "UNION ALL SELECT c.parent_id FROM concepts c JOIN p ON c.id = p.parent_id) " +
            "SELECT parent_id FROM p WHERE parent_id IS NOT NULL",
            new { c = conceptId });

        foreach (var pid in parents)
        {
            var plc = await connection.QueryFirstOrDefaultAsync<LcRow>(
                "SELECT mean, stdev, evidence FROM learner_concept WHERE user_id=@u AND concept_id=@c",
                new { u = userId, c = pid });

            double m2 = plc?.mean ?? 1000;
            double s2 = plc?.stdev ?? 350;
            int e2 = plc?.evidence ?? 0;

            m2 += _parentPropagate * delta;
            s2 = Math.Max(150, s2 * 0.98); // gently reduce uncertainty
            await UpsertLearnerConcept(connection, userId, pid, m2, s2, e2);
        }
    }

    private static double UpdateUncertainty(double stdev, double outcome, double p)
    {
        // If result surprises us, increase uncertainty; otherwise decay
        double surprise = Math.Abs(outcome - p);
        double up = stdev + (50 * surprise);
        double down = Math.Max(120, stdev * 0.95);
        return (surprise > 0.3) ? up : down;
    }

    private static async Task UpsertLearnerConcept(SqlConnection conn, Guid u, Guid c, double mean, double stdev, int evidence)
    {
        await conn.ExecuteAsync(@"
MERGE learner_concept AS target
USING (SELECT @u AS user_id, @c AS concept_id) AS src
ON (target.user_id = src.user_id AND target.concept_id = src.concept_id)
WHEN MATCHED THEN UPDATE SET mean=@mean, stdev=@stdev, evidence=@evid, last_seen_at=SYSUTCDATETIME()
WHEN NOT MATCHED THEN INSERT (user_id, concept_id, mean, stdev, evidence, last_seen_at)
VALUES (@u, @c, @mean, @stdev, @evid, SYSUTCDATETIME());",
        new { u, c, mean, stdev, evid = evidence });
    }

    private sealed class LcRow { public double mean { get; set; } public double stdev { get; set; } public int evidence { get; set; } }
}
