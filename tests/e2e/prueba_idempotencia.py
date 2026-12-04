"""Prueba manual 2.12 (docs/pruebas-de-fallo.md): la misma Idempotency-Key con otro carrito responde 409.

Con el sistema levantado (`docker compose up -d --build`):

    python tests/e2e/prueba_idempotencia.py

Inicia sesion como el cliente igual que la web (Authorization Code + PKCE), crea UN pedido de prueba y repite la request con la
misma clave: primero con el mismo carrito (200, mismo pedido) y despues con otro (409, ningun pedido nuevo).
Solo usa la biblioteca estandar de Python 3. Sale con codigo 1 si algo no sale como se espera.
"""
import base64, hashlib, json, os, re, subprocess, sys, urllib.error, urllib.parse, urllib.request, uuid
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
API, WEB = "http://localhost:5001", "http://localhost:3000"
KC = "http://localhost:8081/realms/mercadoya/protocol/openid-connect"
USER, PASSWORD = "cliente@mercadoya.local", "Cliente123!"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


def login():
    """Mismo flujo que la web: Authorization Code + PKCE, con redirect a la web en :3000."""
    opener = urllib.request.build_opener(NoRedirect)
    verifier = base64.urlsafe_b64encode(os.urandom(32)).rstrip(b"=").decode()
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    redirect = WEB + "/"
    q = urllib.parse.urlencode({"client_id": "web", "response_type": "code", "scope": "openid", "redirect_uri": redirect,
                                "code_challenge": challenge, "code_challenge_method": "S256"})
    first = opener.open(f"{KC}/auth?{q}")
    cookies = "; ".join(c.split(";", 1)[0] for c in first.headers.get_all("Set-Cookie") or [])
    action = re.search(r'action="([^"]+)"', first.read().decode()).group(1).replace("&amp;", "&")
    try:
        opener.open(urllib.request.Request(action, urllib.parse.urlencode({"username": USER, "password": PASSWORD}).encode(),
                                           headers={"Cookie": cookies}))
        raise RuntimeError("Keycloak no redirigio (usuario o clave incorrectos?)")
    except urllib.error.HTTPError as e:
        location = e.headers["Location"]
    code = urllib.parse.parse_qs(urllib.parse.urlparse(location).query)["code"][0]
    body = urllib.parse.urlencode({"grant_type": "authorization_code", "client_id": "web", "code": code,
                                   "redirect_uri": redirect, "code_verifier": verifier}).encode()
    return json.loads(urllib.request.urlopen(f"{KC}/token", body).read())["access_token"]


def post_order(token, key, items):
    body = json.dumps({"items": [{"productId": p, "quantity": q} for p, q in items], "deliveryMethod": "Retiro",
                       "contactPhone": "11 5555-1234", "contactEmail": "cliente@mercadoya.local"}).encode()
    req = urllib.request.Request(API + "/api/v1/orders", data=body, method="POST", headers={
        "Content-Type": "application/json", "Authorization": f"Bearer {token}", "Idempotency-Key": key})
    try:
        r = urllib.request.urlopen(req, timeout=30)
        return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e:
        raw = e.read()
        try: return e.code, json.loads(raw)
        except ValueError: return e.code, raw.decode(errors="replace")


def count_orders():
    out = subprocess.run(["docker", "compose", "exec", "-T", "postgres", "psql", "-U", "mercadoya", "-d", "mercadoya", "-tAc",
                          'SELECT count(*) FROM pedidos."Order"'], cwd=REPO, capture_output=True, text=True).stdout.strip()
    return int(out)


failures = 0
def check(desc, ok, detail=""):
    global failures
    failures += 0 if ok else 1
    print(f"[{'OK ' if ok else 'MAL'}] {desc}" + (f"  ->  {detail}" if detail else ""), flush=True)


token = login()
key = "prueba-212-" + uuid.uuid4().hex[:8]
n0 = count_orders()
print(f"Pedidos antes de empezar (N): {n0}   Idempotency-Key de la prueba: {key}")

s1, o1 = post_order(token, key, [(1, 1)])
n1 = count_orders()
check("1. Crear el pedido: 202 y estado Pendiente", s1 == 202 and isinstance(o1, dict) and o1.get("status") == "Pendiente", f"{s1}")
check("   Hay un pedido mas (N+1)", n1 == n0 + 1, f"{n0} -> {n1}")

s2, o2 = post_order(token, key, [(1, 1)])
n2 = count_orders()
check("2. Misma clave y mismo carrito: 200 y el mismo pedido", s2 == 200 and isinstance(o2, dict) and o2.get("id") == o1.get("id"), f"{s2}")
check("   No se creo otro pedido (N+1)", n2 == n1, f"{n1} -> {n2}")

s3, o3 = post_order(token, key, [(1, 2)])
n3 = count_orders()
title = o3.get("title") if isinstance(o3, dict) else None
check("3. Misma clave y otra cantidad: 409 'Clave de idempotencia reutilizada'", s3 == 409 and title == "Clave de idempotencia reutilizada", f"{s3} {title}")
check("   No se creo otro pedido (N+1)", n3 == n1, f"{n1} -> {n3}")

s4, o4 = post_order(token, key, [(2, 1)])
n4 = count_orders()
check("4. Misma clave y otro producto: 409", s4 == 409, f"{s4}")
check("   No se creo otro pedido (N+1)", n4 == n1, f"{n1} -> {n4}")

print("\nTodo OK" if not failures else f"\n{failures} comprobaciones fallaron")
sys.exit(1 if failures else 0)
