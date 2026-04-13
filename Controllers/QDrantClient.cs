// using System.Text.Json.Nodes;

// namespace plato18api.Core.Vector;

// public record VectorPoint(string Id, float[] Vector, JsonObject Payload);

// public interface IQdrant
// {
//     // Upsert a batch of points into a collection (create collection elsewhere)
//     Task UpsertAsync(string collection, IEnumerable<VectorPoint> points);

//     // Vector search
//     Task<IReadOnlyList<(string Id, double Score, JsonObject Payload)>> SearchAsync(
//         string collection, float[] vector, int topK, JsonObject? filter = null);
// }