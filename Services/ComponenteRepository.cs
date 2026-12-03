using Google.Cloud.Firestore;
using ApiNexusPC.Models;

namespace ApiNexusPC.Services;

public sealed class ComponenteRepository(FirestoreDb db)
{
    public const double TipoCambioPen = 3.75;
    public const int IgvPorcentaje = 18;
    public static readonly IReadOnlyDictionary<string, int> CuponesDescuento = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["NEXUS10"] = 10,
        ["OVERCLOCK"] = 10,
        ["SILICON"] = 10,
        ["CYBER20"] = 20
    };
    public static readonly string[] EstadosPedidoValidos =
    [
        "PAGO CONFIRMADO",
        "EN PREPARACIÓN",
        "EN CAMINO",
        "ENTREGADO"
    ];

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(120);
    private static readonly SemaphoreSlim CacheLock = new(1, 1);
    private static IReadOnlyList<Componente>? _cachedItems;
    private static IReadOnlyList<Componente>? _lastKnownSnapshot;
    private static DateTime _cacheExpiresAtUtc = DateTime.MinValue;

    private CollectionReference Collection => db.Collection("componentes");
    private CollectionReference PedidosCollection => db.Collection("pedidos");

    private static bool HasValidCache() =>
        _cachedItems is not null && DateTime.UtcNow < _cacheExpiresAtUtc;

    private static void InvalidateCache()
    {
        _cachedItems = null;
        _cacheExpiresAtUtc = DateTime.MinValue;
    }

    private static IReadOnlyList<Componente> BuildFallbackSeeds()
    {
        var now = DateTime.UtcNow;
        return ObtenerSemillas()
            .Select((c, idx) =>
            {
                c.Id = $"seed-{idx + 1}";
                c.Version = 1;
                c.Deleted = false;
                c.UpdatedAtUtc = now;
                return c;
            })
            .OrderBy(x => x.Nombre)
            .ToList()
            .AsReadOnly();
    }

    public async Task<IReadOnlyList<Componente>> GetAllAsync(CancellationToken ct = default)
    {
        if (HasValidCache())
        {
            return _cachedItems!;
        }

        await CacheLock.WaitAsync(ct);
        try
        {
            if (HasValidCache())
            {
                return _cachedItems!;
            }

            try
            {
                var snapshot = await Collection
                    .WhereEqualTo("Deleted", false)
                    .GetSnapshotAsync(ct);
                var items = snapshot.Documents
                    .Select(d =>
                    {
                        var item = d.ConvertTo<Componente>();
                        item.Id = d.Id;
                        return item;
                    })
                    .OrderBy(x => x.Nombre)
                    .ToList()
                    .AsReadOnly();

                _cachedItems = items;
                _lastKnownSnapshot = items;
                _cacheExpiresAtUtc = DateTime.UtcNow.Add(CacheTtl);
                return items;
            }
            catch (Exception ex) when (_lastKnownSnapshot is not null)
            {
                Console.Error.WriteLine($"[ComponenteRepository] Error al consultar Firestore, usando caché de respaldo: {ex.Message}");
                _cachedItems = _lastKnownSnapshot;
                _cacheExpiresAtUtc = DateTime.UtcNow.AddSeconds(60);
                return _lastKnownSnapshot;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ComponenteRepository] Firestore inaccesible o sin cuota ({ex.Message}). Sirviendo catálogo semilla de respaldo por 120s.");
                var fallback = BuildFallbackSeeds();
                _cachedItems = fallback;
                _cacheExpiresAtUtc = DateTime.UtcNow.Add(CacheTtl);
                return fallback;
            }
        }
        finally
        {
            CacheLock.Release();
        }
    }

    public async Task<Componente?> GetAsync(string id, CancellationToken ct = default)
    {
        if (HasValidCache())
        {
            return _cachedItems!.FirstOrDefault(x => x.Id == id);
        }

        if (id.StartsWith("seed-", StringComparison.OrdinalIgnoreCase))
        {
            return BuildFallbackSeeds().FirstOrDefault(x => x.Id == id);
        }

        var snap = await Collection.Document(id).GetSnapshotAsync(ct);
        if (!snap.Exists) return null;
        var item = snap.ConvertTo<Componente>();
        item.Id = snap.Id;
        return item.Deleted ? null : item;
    }

    public async Task<Componente> CreateAsync(ComponenteInput input, CancellationToken ct = default)
    {
        var doc = Collection.Document();
        var item = new Componente
        {
            Id = doc.Id,
            Nombre = input.Nombre.Trim(),
            Categoria = input.Categoria?.Trim() ?? "General",
            Marca = input.Marca?.Trim() ?? "Genérico",
            Precio = input.Precio,
            Stock = input.Stock,
            Descripcion = input.Descripcion ?? "",
            Imagen = input.Imagen ?? "",
            Version = 1,
            Deleted = false,
            UpdatedAtUtc = DateTime.UtcNow
        };
        await doc.SetAsync(item, cancellationToken: ct);
        InvalidateCache();
        return item;
    }

    public async Task<Componente?> UpdateAsync(string id, ComponenteUpdate input, CancellationToken ct = default)
    {
        var doc = Collection.Document(id);
        var updated = await db.RunTransactionAsync(async transaction =>
        {
            var snap = await transaction.GetSnapshotAsync(doc);
            if (!snap.Exists) return null;
            var current = snap.ConvertTo<Componente>();
            if (current.Deleted) return null;
            if (current.Version != input.BaseVersion)
            {
                throw new InvalidOperationException(
                    $"Conflicto de concurrencia en #{id}: El componente cambió en otro dispositivo. Versión actual en Firestore: {current.Version}.");
            }

            var next = new Componente
            {
                Id = current.Id,
                Nombre = input.Nombre.Trim(),
                Categoria = input.Categoria?.Trim() ?? current.Categoria,
                Marca = input.Marca?.Trim() ?? current.Marca,
                Precio = input.Precio,
                Stock = input.Stock,
                Descripcion = input.Descripcion ?? current.Descripcion,
                Imagen = input.Imagen ?? current.Imagen,
                Version = current.Version + 1,
                Deleted = false,
                UpdatedAtUtc = DateTime.UtcNow
            };
            transaction.Set(doc, next);
            return next;
        }, cancellationToken: ct);

        if (updated is not null)
        {
            InvalidateCache();
        }
        return updated;
    }

    public async Task<bool> DeleteAsync(string id, int baseVersion, CancellationToken ct = default)
    {
        var doc = Collection.Document(id);
        var deleted = await db.RunTransactionAsync(async transaction =>
        {
            var snap = await transaction.GetSnapshotAsync(doc);
            if (!snap.Exists) return false;
            var current = snap.ConvertTo<Componente>();
            if (current.Deleted) return false;
            if (current.Version != baseVersion)
            {
                throw new InvalidOperationException(
                    $"Conflicto de concurrencia al eliminar #{id}: Versión actual: {current.Version}.");
            }

            current.Id = snap.Id;
            current.Deleted = true;
            current.Version++;
            current.UpdatedAtUtc = DateTime.UtcNow;
            transaction.Set(doc, current);
            return true;
        }, cancellationToken: ct);

        if (deleted)
        {
            InvalidateCache();
        }
        return deleted;
    }

    public async Task<int> SeedInitialDataAsync(CancellationToken ct = default)
    {
        var snapshot = await Collection.Limit(1).GetSnapshotAsync(ct);
        if (snapshot.Count > 0)
        {
            return 0; // Ya contiene datos
        }

        var semillas = ObtenerSemillas();
        var batch = db.StartBatch();
        foreach (var c in semillas)
        {
            var doc = Collection.Document();
            c.Id = doc.Id;
            c.Version = 1;
            c.Deleted = false;
            c.UpdatedAtUtc = DateTime.UtcNow;
            batch.Set(doc, c);
        }
        await batch.CommitAsync(ct);
        InvalidateCache();
        return semillas.Count;
    }

    public async Task<(IReadOnlyList<Componente> Componentes, Pedido Pedido)> CheckoutAsync(CheckoutRequest request, CancellationToken ct = default)
    {
        var grouped = request.Items
            .GroupBy(i => i.Id)
            .Select(g => new CheckoutItemInput(g.Key, g.Sum(x => x.Cantidad)))
            .ToList();

        var rawOrderNum = (request.NumeroPedido ?? "").Trim().ToUpperInvariant();
        var numeroPedido = !string.IsNullOrWhiteSpace(rawOrderNum) && !rawOrderNum.Contains('/')
            ? rawOrderNum
            : $"NX-{Random.Shared.Next(100000, 999999)}";

        var cuponNorm = (request.Cupon ?? "").Trim().ToUpperInvariant();
        var descuentoPorc = CuponesDescuento.TryGetValue(cuponNorm, out var porc) ? porc / 100.0 : 0.0;

        var result = await db.RunTransactionAsync(async transaction =>
        {
            var snapshots = new List<(DocumentReference Doc, Componente Item, int Cantidad)>();

            // Firestore requiere leer todos los documentos antes de escribir en la transacción
            foreach (var entry in grouped)
            {
                var doc = Collection.Document(entry.Id);
                var snap = await transaction.GetSnapshotAsync(doc);
                if (!snap.Exists)
                    throw new KeyNotFoundException($"Componente #{entry.Id} no encontrado.");

                var current = snap.ConvertTo<Componente>();
                current.Id = snap.Id;
                if (current.Deleted)
                    throw new KeyNotFoundException($"Componente #{entry.Id} no disponible.");
                if (current.Stock < entry.Cantidad)
                    throw new InvalidOperationException($"Stock insuficiente para \"{current.Nombre}\" (disponibles: {current.Stock}).");

                snapshots.Add((doc, current, entry.Cantidad));
            }

            var updatedComponentes = new List<Componente>();
            var pedidoItems = new List<PedidoItem>();
            var now = DateTime.UtcNow;
            double subtotal = 0;

            foreach (var (doc, current, cantidad) in snapshots)
            {
                current.Stock -= cantidad;
                current.Version++;
                current.UpdatedAtUtc = now;
                transaction.Set(doc, current);
                updatedComponentes.Add(current);

                subtotal += current.Precio * cantidad;
                pedidoItems.Add(new PedidoItem
                {
                    Id = current.Id,
                    Nombre = current.Nombre,
                    Cantidad = cantidad,
                    PrecioUnitario = current.Precio
                });
            }

            var descuento = Math.Round(subtotal * descuentoPorc, 2);
            var baseImponible = Math.Max(0, subtotal - descuento);
            var impuesto = Math.Round(baseImponible * (IgvPorcentaje / 100.0), 2);
            var total = Math.Round(baseImponible + impuesto, 2);

            var pedido = new Pedido
            {
                Id = numeroPedido,
                NumeroPedido = numeroPedido,
                Items = pedidoItems,
                Subtotal = Math.Round(subtotal, 2),
                Descuento = descuento,
                Cupon = descuentoPorc > 0 ? cuponNorm : null,
                Impuesto = impuesto,
                Total = total,
                Estado = "PAGO CONFIRMADO",
                CreatedAtUtc = now
            };

            transaction.Set(PedidosCollection.Document(numeroPedido), pedido);
            return (updatedComponentes, pedido);
        }, cancellationToken: ct);

        InvalidateCache();
        return (result.updatedComponentes, result.pedido);
    }

    public async Task<Pedido?> GetPedidoAsync(string numeroPedido, CancellationToken ct = default)
    {
        var clean = (numeroPedido ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean) || clean.Contains('/')) return null;

        var snap = await PedidosCollection.Document(clean).GetSnapshotAsync(ct);
        if (!snap.Exists) return null;
        var pedido = snap.ConvertTo<Pedido>();
        pedido.Id = snap.Id;
        return pedido;
    }

    public async Task<IReadOnlyList<Pedido>> GetPedidosAsync(CancellationToken ct = default)
    {
        var snapshot = await PedidosCollection.Limit(100).GetSnapshotAsync(ct);
        return snapshot.Documents
            .Select(d =>
            {
                var p = d.ConvertTo<Pedido>();
                p.Id = d.Id;
                return p;
            })
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToList();
    }

    public async Task<Pedido?> UpdatePedidoEstadoAsync(string numeroPedido, string estado, CancellationToken ct = default)
    {
        var clean = (numeroPedido ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean) || clean.Contains('/')) return null;

        var estadoNorm = (estado ?? "").Trim().ToUpperInvariant();
        if (!EstadosPedidoValidos.Contains(estadoNorm))
            throw new ArgumentException($"Estado inválido. Valores permitidos: {string.Join(", ", EstadosPedidoValidos)}.");

        var doc = PedidosCollection.Document(clean);
        var snap = await doc.GetSnapshotAsync(ct);
        if (!snap.Exists) return null;

        await doc.UpdateAsync("Estado", estadoNorm, cancellationToken: ct);
        var pedido = snap.ConvertTo<Pedido>();
        pedido.Id = snap.Id;
        pedido.Estado = estadoNorm;
        return pedido;
    }

    public static List<Componente> ObtenerSemillas() => new()
    {
        new Componente { Nombre = "AMD Ryzen 7 7800X3D", Categoria = "Procesadores", Marca = "AMD", Precio = 449.99, Stock = 15, Descripcion = "Procesador de 8 núcleos y 16 hilos con tecnología 3D V-Cache", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAW7xCPjo4FVGshTZgMVI6XT7VpplzFRPEvomG9fkNaA2hr8rncx12NReZMfN9pckPqAQhYxhOVQJ6WBgm3mHbJcbBRnDZ-Xc7peknR1ozA_FqA-g5czVt1rcEv5_3nabSkzqhUSQ4I8-nSIDySWlOoV5sg2ijWOQvlh5I4kQGymECTttUDSW4VqH0RuQ8WoVJm6UYfW57FdNEuw7M2UEhUa8De8ESqit2XZrLqAIcawCHWoI_2zAbFwA" },
        new Componente { Nombre = "Intel Core i7-14700K", Categoria = "Procesadores", Marca = "Intel", Precio = 409.99, Stock = 12, Descripcion = "Procesador de 20 núcleos (8P + 12E) y 28 hilos hasta 5.6 GHz", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAW7xCPjo4FVGshTZgMVI6XT7VpplzFRPEvomG9fkNaA2hr8rncx12NReZMfN9pckPqAQhYxhOVQJ6WBgm3mHbJcbBRnDZ-Xc7peknR1ozA_FqA-g5czVt1rcEv5_3nabSkzqhUSQ4I8-nSIDySWlOoV5sg2ijWOQvlh5I4kQGymECTttUDSW4VqH0RuQ8WoVJm6UYfW57FdNEuw7M2UEhUa8De8ESqit2XZrLqAIcawCHWoI_2zAbFwA" },
        new Componente { Nombre = "NVIDIA GeForce RTX 4070 Super", Categoria = "Tarjetas de Video", Marca = "NVIDIA", Precio = 599.99, Stock = 8, Descripcion = "Tarjeta gráfica de 12GB GDDR6X con arquitectura Ada Lovelace y DLSS 3", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuC1844ShpZyZeeJV9ABTvNTm0nG9iPvj-8MYNZhLIYTcKI94x_u94iMLEkxjzQdl8dCLozBaBZnDpqWiCa3yr6q3Q9JmlVe_bnaYnqdnMCcSZ2ZgF6Sqz1DkIt2BmXv5ekCxaXDloyNRPe487sLG5Vf4SZDGrn7bJU8VtJymASrigbNw6j4AG2dsqTzFqw2UDyvyxR55y_KDZGXFWkmx06ABfxkKcfBn926h2mb_5Iu-LPtPxO-k1N0Jg" },
        new Componente { Nombre = "AMD Radeon RX 7800 XT", Categoria = "Tarjetas de Video", Marca = "AMD", Precio = 499.99, Stock = 10, Descripcion = "Tarjeta gráfica con 16GB GDDR6 y arquitectura RDNA 3 para gaming 1440p", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAMfzipTGwY8zNGGjm87vx-rW4AsXZNrK2LFLK_zHTOP7yfBoouEFz6ZJ4HBjhF3xJLC1MwPewRNy_zD5f15cmlw0sgZLaCXeNQCjDYXHbb8lscIcCtxuEnJrxSP5PzsV_o-OexaWbfWmVJBkcWxGrmWbMTykadqyzw4QZb7Ute_BihsJ2Ux-nwTItJPu1SDXKgAG3-sUM_SUMfL14jJH3qKaIcQpLK4-YIibsFpzIkOAl76LAI1HMpow" },
        new Componente { Nombre = "Corsair Vengeance DDR5 32GB (2x16GB)", Categoria = "Memorias RAM", Marca = "Corsair", Precio = 114.99, Stock = 25, Descripcion = "Kit de memoria RAM DDR5 6000MHz CL30 con perfiles AMD EXPO e Intel XMP", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAliGMJinp3P3neQ--a-QONZGPp3Ck0fbyRkKUTnE9AKopUyo39HBTNx2zhTM9vuhyla4rFixA5pwzM4A_3scQ93xxlyeCsY0Vgir0xzGm45OfI-DtZOc6cLu46tCngaykTQwMox2mrODRNkjVTbtt5CzjuTjoljkq2eUNVy1jMhZasbybLmzz0UKmBHCdmjqC3yEYgSrz8KSdWP_i7-uFHo_53H1LeL2Nm81QzuLXJsf4jbjYi-ojl0g" },
        new Componente { Nombre = "Kingston Fury Beast DDR4 16GB (2x8GB)", Categoria = "Memorias RAM", Marca = "Kingston", Precio = 45.50, Stock = 30, Descripcion = "Memoria RAM DDR4 3200MHz CL16 con disipador de perfil bajo", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAliGMJinp3P3neQ--a-QONZGPp3Ck0fbyRkKUTnE9AKopUyo39HBTNx2zhTM9vuhyla4rFixA5pwzM4A_3scQ93xxlyeCsY0Vgir0xzGm45OfI-DtZOc6cLu46tCngaykTQwMox2mrODRNkjVTbtt5CzjuTjoljkq2eUNVy1jMhZasbybLmzz0UKmBHCdmjqC3yEYgSrz8KSdWP_i7-uFHo_53H1LeL2Nm81QzuLXJsf4jbjYi-ojl0g" },
        new Componente { Nombre = "Samsung 990 PRO 2TB NVMe M.2", Categoria = "Almacenamiento", Marca = "Samsung", Precio = 179.99, Stock = 20, Descripcion = "SSD PCIe 4.0 con velocidades de lectura de hasta 7450 MB/s y escritura de 6900 MB/s", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAMkOjWilsINxkkIbA4yp4HozrevtMMectUf3Y-qlrcWAnCRdE1w41ls326S2H0NYNPAldxn-lWlIm7WYxCaL7Kc6esDOl3F6ijxpzgQT4hcBmzSYxdOQhiZEv6_Hrcidb9RB6zVu8Rne2WEIrczFFS2SK-rR7_3m_jyypid6WgRTiQ-aS_RXJ14ogAAmcq6-zZC_ynbGbOXsUlx8KC3tEMFC_eR2KjIRhekTTbJ8Glt0Z9_PQ_Plyw8Q" },
        new Componente { Nombre = "Kingston NV2 1TB NVMe M.2", Categoria = "Almacenamiento", Marca = "Kingston", Precio = 62.00, Stock = 35, Descripcion = "SSD PCIe 4.0 NVMe ideal para almacenamiento rápido en portátiles y PC de escritorio", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuAMkOjWilsINxkkIbA4yp4HozrevtMMectUf3Y-qlrcWAnCRdE1w41ls326S2H0NYNPAldxn-lWlIm7WYxCaL7Kc6esDOl3F6ijxpzgQT4hcBmzSYxdOQhiZEv6_Hrcidb9RB6zVu8Rne2WEIrczFFS2SK-rR7_3m_jyypid6WgRTiQ-aS_RXJ14ogAAmcq6-zZC_ynbGbOXsUlx8KC3tEMFC_eR2KjIRhekTTbJ8Glt0Z9_PQ_Plyw8Q" },
        new Componente { Nombre = "ASUS TUF Gaming B650-PLUS WiFi", Categoria = "Placas Madre", Marca = "ASUS", Precio = 219.99, Stock = 14, Descripcion = "Tarjeta madre ATX para socket AM5 con soporte DDR5, PCIe 5.0 y Wi-Fi 6", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuCGsuCX4K4FAcDiwVz0x_Rqj2xV7HQmJqRRPYpcZR2LwRF9ITJaCkLd8MQluIVLbWvVaAjKMId5Kr3WLKL-S1czps2PqD0b3sBX3bw_8OyR4WR_bxqOC_l7FKo8XRFikvCTria0hUdQzFcx0n60teF6cFdCofpQE98vXH-nf6LfIQZSIgBez8Kj65ipsHRreDaxeNzwHC6-OTV7HXqjs8RKFc_D9qu7DMxwv0kWKJxdqSkSoBw6AXx_Qg" },
        new Componente { Nombre = "Corsair RM750e 750W 80 Plus Gold", Categoria = "Fuentes de Poder", Marca = "Corsair", Precio = 99.99, Stock = 16, Descripcion = "Fuente de poder totalmente modular, estándar ATX 3.0 y PCIe 5.0", Imagen = "https://lh3.googleusercontent.com/aida-public/AB6AXuC1844ShpZyZeeJV9ABTvNTm0nG9iPvj-8MYNZhLIYTcKI94x_u94iMLEkxjzQdl8dCLozBaBZnDpqWiCa3yr6q3Q9JmlVe_bnaYnqdnMCcSZ2ZgF6Sqz1DkIt2BmXv5ekCxaXDloyNRPe487sLG5Vf4SZDGrn7bJU8VtJymASrigbNw6j4AG2dsqTzFqw2UDyvyxR55y_KDZGXFWkmx06ABfxkKcfBn926h2mb_5Iu-LPtPxO-k1N0Jg" }
    };
}
