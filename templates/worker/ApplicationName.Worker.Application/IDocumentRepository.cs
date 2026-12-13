using System.Linq.Expressions;
using ApplicationName.Worker.Application.Documents;

namespace ApplicationName.Worker.Application;

public interface IDocumentRepository
{
    Task<T> GetAsync<T>(Expression<Func<T, bool>> expr) where T : DocumentBase;

    Task<IEnumerable<T>> GetAllAsync<T>() where T : DocumentBase;

    Task<IEnumerable<DocumentBase>> GetAllByTypeAsync(Type documentType);

    Task<DocumentBase?> GetByIdAndTypeAsync(Guid id, Type documentType);

    Task UpsertAsync(ExampleDocument document);

    /// <summary>Inserts the document unless its id exists and refreshes its projection either way.</summary>
    /// <returns>The stored document if one already existed; otherwise null.</returns>
    Task<ExampleDocument?> InsertIfAbsentAsync(ExampleDocument document);
}