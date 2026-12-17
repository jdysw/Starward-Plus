namespace Starward.Platforms.Custom;

public interface ICustomGameStore
{
    IReadOnlyList<CustomGameRecord> GetAll();

    CustomGameRecord? GetById(string id);

    void Upsert(CustomGameRecord record);

    void Delete(string id);
}
