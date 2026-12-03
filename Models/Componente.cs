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

public sealed record CheckoutRequest(
    IReadOnlyList<CheckoutItemInput> Items,
    string? NumeroPedido = null,
    string? Cupon = null
);

public sealed record PedidoEstadoUpdate(string Estado);

[FirestoreData]
public sealed class PedidoItem
{
    [FirestoreProperty]
    public string Id { get; set; } = "";

    [FirestoreProperty]
    public string Nombre { get; set; } = "";

    [FirestoreProperty]
    public int Cantidad { get; set; }

    [FirestoreProperty]
    public double PrecioUnitario { get; set; }
}

[FirestoreData]
public sealed class Pedido
{
    [FirestoreDocumentId]
    public string Id { get; set; } = "";

    [FirestoreProperty]
    public string NumeroPedido { get; set; } = "";

    [FirestoreProperty]
    public List<PedidoItem> Items { get; set; } = new();

    [FirestoreProperty]
    public double Subtotal { get; set; }

    [FirestoreProperty]
    public double Descuento { get; set; }

    [FirestoreProperty]
    public string? Cupon { get; set; }

    [FirestoreProperty]
    public double Impuesto { get; set; }

    [FirestoreProperty]
    public double Total { get; set; }

    [FirestoreProperty]
    public string Estado { get; set; } = "PAGO CONFIRMADO";

    [FirestoreProperty]
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
