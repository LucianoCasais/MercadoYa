using MercadoYa.Modules.Catalogo;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Reglas que garantiza la base del catalogo aunque se escriba por fuera de la API (un script o un servicio futuro):
/// validaciones con CHECK, arbol de categorias sin ciclos ni raices repetidas e indice de busqueda alineado con SearchText.
/// Cada caso corre en una transaccion que se deshace: no deja datos.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class CatalogSchemaTests(PostgresFixture pg)
{
    private const string Unique = "23505", Check = "23514", ForeignKey = "23503", TooLong = "22001";

    /// Ejecuta el SQL y devuelve el error de PostgreSQL (o null si paso). Siempre deshace la transaccion.
    private async Task<PostgresException?> TryAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            await cmd.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException ex)
        {
            return ex;
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    private static string Name(string prefix) => $"{prefix} {Guid.NewGuid():N}";

    /// Raiz (nivel 1), hija (nivel 2) y nieta (nivel 3) en la misma transaccion; devuelve el SQL que las crea.
    private static string Tree(string root, string child, string leaf) => $"""
        INSERT INTO catalogo."Category" ("Name") VALUES ('{root}');
        INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel")
          SELECT '{child}', "Id", 2, 1 FROM catalogo."Category" WHERE "Name" = '{root}';
        INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel")
          SELECT '{leaf}', "Id", 3, 2 FROM catalogo."Category" WHERE "Name" = '{child}';
        """;

    private static string IdOf(string name) => $"""(SELECT "Id" FROM catalogo."Category" WHERE "Name" = '{name}')""";

    // ---- Categorias ----

    [Fact]
    public async Task Dos_raices_con_el_mismo_nombre_las_rechaza_la_base()
    {
        var root = Name("Raiz");

        var ex = await TryAsync($"""INSERT INTO catalogo."Category" ("Name") VALUES ('{root}'), ('{root}');""");

        Assert.Equal((Unique, "ux_category_parent_name"), (ex?.SqlState, ex?.ConstraintName));
    }

    [Fact]
    public async Task Dos_hermanas_no_pueden_llamarse_igual_pero_primas_si()
    {
        var (a, b, sub) = (Name("A"), Name("B"), Name("Sub"));
        var roots = $"""INSERT INTO catalogo."Category" ("Name") VALUES ('{a}'), ('{b}');""";
        string Child(string parent) =>
            $"""INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel") VALUES ('{sub}', {IdOf(parent)}, 2, 1);""";

        var hermanas = await TryAsync(roots + Child(a) + Child(a));
        var primas = await TryAsync(roots + Child(a) + Child(b));

        Assert.Equal(Unique, hermanas?.SqlState);
        Assert.Null(primas);
    }

    [Fact]
    public async Task Un_ciclo_entre_categorias_es_imposible()
    {
        var (root, child, leaf) = (Name("R"), Name("C"), Name("H"));

        // La raiz pasa a colgar de su propia nieta: con su nivel (1) o con el que le tocaria (4), siempre falla.
        var mismoNivel = await TryAsync(Tree(root, child, leaf) +
            $"""UPDATE catalogo."Category" SET "ParentId" = {IdOf(leaf)}, "ParentLevel" = 3 WHERE "Name" = '{root}';""");
        var nivelCuatro = await TryAsync(Tree(root, child, leaf) +
            $"""UPDATE catalogo."Category" SET "ParentId" = {IdOf(leaf)}, "ParentLevel" = 3, "Level" = 4 WHERE "Name" = '{root}';""");

        Assert.Equal((Check, "ck_category_level"), (mismoNivel?.SqlState, mismoNivel?.ConstraintName));
        Assert.NotNull(nivelCuatro);   // CHECK de nivel maximo, o la hija que apunta a (raiz, nivel 1) impide cambiarle el nivel
        Assert.Contains(nivelCuatro!.SqlState, new[] { Check, ForeignKey });
    }

    [Fact]
    public async Task Una_categoria_no_puede_ser_madre_de_si_misma()
    {
        var (root, child, leaf) = (Name("R"), Name("C"), Name("H"));

        var ex = await TryAsync(Tree(root, child, leaf) +
            $"""UPDATE catalogo."Category" SET "ParentId" = "Id", "ParentLevel" = "Level" WHERE "Name" = '{child}';""");

        Assert.Equal((Check, "ck_category_level"), (ex?.SqlState, ex?.ConstraintName));
    }

    [Fact]
    public async Task No_hay_cuarto_nivel_ni_se_puede_mentir_el_nivel_del_padre()
    {
        var (root, child, leaf) = (Name("R"), Name("C"), Name("H"));

        var cuarto = await TryAsync(Tree(root, child, leaf) +
            $"""INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel") VALUES ('{Name("N4")}', {IdOf(leaf)}, 4, 3);""");
        var mentido = await TryAsync(Tree(root, child, leaf) +
            $"""INSERT INTO catalogo."Category" ("Name","ParentId","Level","ParentLevel") VALUES ('{Name("X")}', {IdOf(root)}, 3, 2);""");
        var sinNivel = await TryAsync(Tree(root, child, leaf) +
            $"""INSERT INTO catalogo."Category" ("Name","ParentId","Level") VALUES ('{Name("Y")}', {IdOf(root)}, 2);""");

        Assert.Equal(Check, cuarto?.SqlState);
        Assert.Equal((ForeignKey, "fk_category_parent"), (mentido?.SqlState, mentido?.ConstraintName));
        Assert.Equal((ForeignKey, "fk_category_parent"), (sinNivel?.SqlState, sinNivel?.ConstraintName));   // MATCH FULL
    }

    [Fact]
    public async Task Un_arbol_de_tres_niveles_valido_se_acepta() =>
        Assert.Null(await TryAsync(Tree(Name("R"), Name("C"), Name("H"))));

    // ---- Productos ----

    private const string ProductInsert = """INSERT INTO catalogo."Product" ("Name","Description","PriceCents","Stock","CategoryId","ImageUrl") """;
    private const string AnyCategory = """(SELECT min("Id") FROM catalogo."Category")""";

    [Theory]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task Un_nombre_en_blanco_lo_rechaza_la_base(string name)
    {
        var producto = await TryAsync($"""{ProductInsert} VALUES ('{name}', '', 100, 1, {AnyCategory}, NULL);""");
        var categoria = await TryAsync($"""INSERT INTO catalogo."Category" ("Name") VALUES ('{name}');""");

        Assert.Equal(Check, producto?.SqlState);
        Assert.Equal(Check, categoria?.SqlState);
    }

    [Fact]
    public async Task La_descripcion_admite_hasta_2000_caracteres()
    {
        var justa = await TryAsync($"""{ProductInsert} VALUES ('x', repeat('a', 2000), 100, 1, {AnyCategory}, NULL);""");
        var larga = await TryAsync($"""{ProductInsert} VALUES ('x', repeat('a', 2001), 100, 1, {AnyCategory}, NULL);""");

        Assert.Null(justa);
        Assert.Equal(TooLong, larga?.SqlState);
    }

    [Theory]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/img/productos/../x.svg", false)]
    [InlineData("https://cdn.example.com/a b.png", false)]
    [InlineData("ftp://cdn.example.com/a.png", false)]
    [InlineData("HTTPS://CDN.example.com/a.png", true)]
    [InlineData("/img/productos/yerba-mate-1-kg.svg", true)]
    public async Task La_imagen_tiene_que_ser_una_URL_http_o_una_ruta_de_productos(string url, bool valid)
    {
        var ex = await TryAsync($"""{ProductInsert} VALUES ('x', '', 100, 1, {AnyCategory}, '{url}');""");

        if (valid) Assert.Null(ex);
        else Assert.Equal(Check, ex?.SqlState);
    }

    // ---- Indice de busqueda ----

    [Fact]
    public void El_indice_de_busqueda_usa_las_mismas_cadenas_que_SearchText()
    {
        // Si cambian, la busqueda sigue funcionando pero deja de usar el indice de trigramas (ver docs/catalogo-er.md, seccion 5).
        var schema = File.ReadAllText(PostgresFixture.RepoFile("infra", "postgres", "init", "02-mercadoya-schema.sql"));

        Assert.Contains($"""translate(lower("Name"), '{SearchText.Accented}', '{SearchText.Plain}') gin_trgm_ops""", schema);
    }
}
