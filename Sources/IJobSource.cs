namespace JobsScanner.Sources;

public interface IJobSource
{
    string Id { get; }
    Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http);
}
