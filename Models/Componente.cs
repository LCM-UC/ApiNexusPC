using Google.Cloud.Firestore;

namespace ApiNexusPC.Models;

[FirestoreData]
public sealed class Componente
{
    [FirestoreDocumentId]
    public string Id { get; set; } = "";

    [FirestoreProperty]
    public string Nombre { get; set; } = "";

    [FirestoreProperty]
    public string Categoria { get; set; } = "";

    [FirestoreProperty]
    public string Marca { get; set; } = "";

    [FirestoreProperty]
    public double Precio { get; set; }

    [FirestoreProperty]
    public int Stock { get; set; }

    [FirestoreProperty]
    public string Descripcion { get; set; } = "";

    [FirestoreProperty]
    public string Imagen { get; set; } = "";

    [FirestoreProperty]
    public int Version { get; set; } = 1;

    [FirestoreProperty]
    public bool Deleted { get; set; } = false;

    [FirestoreProperty]
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record ComponenteInput(
    string Nombre,
    string Categoria,
    string Marca,
    double Precio,
    int Stock,
    string? Descripcion,
    string? Imagen
);

public sealed record ComponenteUpdate(
    string Nombre,
    string Categoria,
    string Marca,
    double Precio,
    int Stock,
    string? Descripcion,
    string? Imagen,
    int BaseVersion
);

public sealed record AdminLoginRequest(string Usuario, string Password);

public sealed record CheckoutItemInput(string Id, int Cantidad);

public sealed record CheckoutRequest(IReadOnlyList<CheckoutItemInput> Items);
