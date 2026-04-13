// namespace plato18api.MemoryModels;

// public record Concept(Guid Id, string Name, string? Description, Guid? ParentId);
// public record LearnerConcept(Guid UserId, Guid ConceptId, double Mean, double Stdev, int Evidence, DateTime? LastSeenAt);
// public record Item(Guid Id, string Type, string Ref, double Difficulty, string? MetadataJson);
// public record ItemConcept(Guid ItemId, Guid ConceptId, double Weight);

// public enum EventType { View, Quiz, QA, Hint, Replay, Complete }

// public record EventLog(
//     Guid Id, Guid UserId, Guid? ItemId, Guid? ConceptId,
//     EventType Type, double? Outcome, int? TimeSpentS,
//     DateTime CreatedAt, string? PayloadJson);

// public record NextItemRequest(
//     Guid UserId, IEnumerable<Guid> TargetConcepts, int Need = 5,
//     bool BalanceReview = true, bool PreferAnimation = true, int TimeBudgetMin = 10);

// public record NextItemRecommendation(
//     Guid ItemId, IEnumerable<Guid> Concepts, string Reason, double Score);