-- BD propia del servicio de pagos (database per service).
\connect payments

-- Un registro por pedido. Status:
--   Aprobado     cobro aprobado (la plata esta cobrada)
--   Rechazado    cobro rechazado por la regla del cobro simulado (no se cobro nada)
--   Reembolsado  cobro aprobado que despues se devolvio (cancelacion o pedido vencido); RefundedAt dice cuando
--   Anulado      se pidio la devolucion antes de que existiera el cobro: un cobro posterior del pedido se rechaza
-- Reason: motivo del rechazo, de una lista cerrada (como Order.Reason). Solo en los Rechazado:
--   ImporteRechazado  la regla del cobro simulado rechazo el importe (centavos terminados en 999)
CREATE TABLE "PaymentRecord" (
  "Id"          uuid PRIMARY KEY,
  "OrderId"     uuid NOT NULL UNIQUE,                    -- un registro por pedido: idempotencia de cobro y devolucion
  "AmountCents" bigint NOT NULL CHECK ("AmountCents" > 0),
  "Status"      varchar(12) NOT NULL CHECK ("Status" IN ('Aprobado','Rechazado','Reembolsado','Anulado')),
  "Reason"      varchar(20) CHECK ("Reason" IN ('ImporteRechazado')),
  "CreatedAt"   timestamptz NOT NULL DEFAULT now(),
  "RefundedAt"  timestamptz,
  CHECK (("Status" = 'Reembolsado') = ("RefundedAt" IS NOT NULL)),
  CHECK (("Status" = 'Rechazado') = ("Reason" IS NOT NULL))
);
