-- Executed by psql in a new UTF-8 database. The only input is the validated row count.
\encoding UTF8
BEGIN;
CREATE TABLE public.orders (
    id integer PRIMARY KEY,
    customer_ref varchar(24) NOT NULL,
    region varchar(12) NOT NULL,
    description text,
    amount numeric(18, 2) NOT NULL,
    paid boolean NOT NULL,
    ordered_at timestamp(6) NOT NULL,
    shipped_at timestamptz(6)
);

INSERT INTO public.orders
SELECT i,
       'C-' || lpad(((i::bigint * 7919) % 75000)::text, 6, '0'),
       (ARRAY['North','South','East','West','Central'])[1 + i % 5],
       CASE WHEN i % 7 <> 0 THEN
           'Livraison café 東京 🌍 #' || i || ' ' || repeat(md5(i::text), 1 + i % 4)
       END,
       ((i::bigint * 104729) % 10000000)::numeric / 100,
       i % 3 <> 0,
       timestamp '2023-01-01' + i * interval '31.000123 seconds',
       CASE WHEN i % 4 <> 0 THEN
           timestamptz '2023-01-03 09:00:00+00' + i * interval '31.000123 seconds'
       END
FROM generate_series(1, :rows) AS g(i);
COMMIT;
ANALYZE public.orders;
