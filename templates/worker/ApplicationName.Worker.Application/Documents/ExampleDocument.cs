using ApplicationName.Shared.Aggregates;
using ApplicationName.Shared.Commands;
using ApplicationName.Worker.Application.DomainEvents;
using ApplicationName.Worker.Contracts.Commands;
using ArgDefender;
using System.Text.Json.Serialization;

namespace ApplicationName.Worker.Application.Documents;

public sealed class ExampleDocument : DocumentBase, IExample
{
    [JsonConstructor]
    private ExampleDocument()
    {
    }

    public ExampleDocument(CreateExampleCommand command)
        : this()
    {
		Guard.Argument(command).NotNull();
		Guard.Argument(command.CorrelationId).NotDefault();
		Guard.Argument(command.Name).NotNull().NotWhiteSpace();
		Guard.Argument(command.Description).NotNull().NotWhiteSpace();
		Guard.Argument(command.ExampleValueObject).NotNull();

        // Stable across redeliveries, so a retried create resolves to the same document.
        Id = command.CorrelationId;
        Created = Updated = DateTime.UtcNow;
        Name = command.Name;
        Description = command.Description;
        ExampleValueObject = new ExampleValueObject(command.ExampleValueObject);
    }

    public ExampleUpdated Handle(UpdateExampleCommand command)
    {
		Guard.Argument(command).NotNull();
		Guard.Argument(command.Description).NotNull().NotWhiteSpace();
		Guard.Argument(command.ExampleValueObject).NotNull();

        Description = command.Description;
        ExampleValueObject = new ExampleValueObject(command.ExampleValueObject);

        return new ExampleUpdated(this);
    }

    public ExampleRemoteCodeSet Handle(SetExampleRemoteCodeCommand command)
    {
		Guard.Argument(command).NotNull();
		Guard.Argument(command.RemoteCode).NotDefault().NotNegative();

        RemoteCode = command.RemoteCode;

        return new ExampleRemoteCodeSet(Id, RemoteCode.Value);
    }

    public static (ExampleDocument aggregate, ExampleCreated domainEvent) Create(CreateExampleCommand command)
    {
        var document = new ExampleDocument(command);
        return (document, new ExampleCreated(document));
    }

    public string Name { get; init; } = string.Empty;

    [JsonInclude]
    public string Description { get; private set; } = string.Empty;

    [JsonInclude]
    public ExampleValueObject ExampleValueObject { get; private set; } = null!;

    [JsonInclude]
    public int? RemoteCode { get; private set; }

    [JsonIgnore]
    IExampleValueObject IExample.ExampleValueObject => ExampleValueObject;
}