using ApplicationName.Shared.Commands;
using ApplicationName.Worker.Application.Documents;
using ApplicationName.Worker.Application.DomainEvents;
using ApplicationName.Worker.Contracts;
using ApplicationName.Worker.Contracts.Commands;
using ArgDefender;

namespace ApplicationName.Worker.Application.Services;

public class ExampleService(IDocumentRepository documentRepository) : IExampleService
{
    public async Task<ExampleCreated> HandleAsync(CreateExampleCommand command)
    {
        Guard.Argument(command).NotNull();

        var (aggregate, domainEvent) = ExampleDocument.Create(command);

        var existing = await documentRepository.InsertIfAbsentAsync(aggregate);

        return existing is null ? domainEvent : new ExampleCreated(existing);
    }

    public async Task<ExampleUpdated> HandleAsync(UpdateExampleCommand command)
    {
        Guard.Argument(command).NotNull();
        Guard.Argument(command.Id).NotDefault();

        var document = await documentRepository.GetAsync<ExampleDocument>(i => i.Id == command.Id)
            ?? throw new DocumentNotFoundException(typeof(ExampleDocument), command.Id);

        var domainEvent = document.Handle(command);

        await documentRepository.UpsertAsync(document);

        return domainEvent;
    }

    public async Task<ExampleRemoteCodeSet> HandleAsync(SetExampleRemoteCodeCommand command)
    {
        Guard.Argument(command).NotNull();
        Guard.Argument(command.Id).NotDefault();

        var document = await documentRepository.GetAsync<ExampleDocument>(i => i.Id == command.Id)
            ?? throw new DocumentNotFoundException(typeof(ExampleDocument), command.Id);

        var domainEvent = document.Handle(command);

        await documentRepository.UpsertAsync(document);

        return domainEvent;
    }
}