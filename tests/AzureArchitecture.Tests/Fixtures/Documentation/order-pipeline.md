# Order pipeline and operating contract

The commerce platform accepts customer orders and stages work for distribution. An HTTP success means acceptance only. The business commits the shipment when the worker writes the fulfillment record.

order-routing-api publishes validated orders to order-intake. order-intake delivers queued orders to fulfillment-worker. fulfillment-worker writes committed fulfillment records to fulfillment-db. fulfillment-worker publishes committed order status events to order-events. The routing API uses order ID plus sales channel as its idempotency key. The worker writes an outbox record in the same transaction and retries its publisher after transient Service Bus faults. The operations team alerts on orders that stay in intake for more than two minutes.

fulfillment-worker reads signed manifests from dispatch-evidence for reconciliation. Reconciliation checks the count, weight and signature reported by the warehouse before closing the daily batch.

Parcel Notify is the contracted SaaS notification service. order-routing-api sends customer receipt requests to Parcel Notify. Parcel Notify receives an order reference, locale and receipt category. The finance team owns settlement and the customer support team owns failed receipts. A notification outage leaves the shipment flow available.
