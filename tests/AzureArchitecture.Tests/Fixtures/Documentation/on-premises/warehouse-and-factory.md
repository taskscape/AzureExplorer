# Northstar site integration

This is the simulated operating architecture for Northstar Distribution. Warsaw runs real-time picking, Lodz assembles temperature-controlled kits, and Katowice posts the financial effects of fulfillment.

## Site inventory

The Warsaw Fulfillment Systems group runs in the on-premises Warsaw DC. Warehouse Bridge is the Service Bus integration service in Warsaw Fulfillment Systems. Warehouse Control is the inventory and picking application in Warsaw Fulfillment Systems. Scanner Broker is the MQTT aggregation service in Warsaw Fulfillment Systems.

The Katowice ERP Systems group runs in the on-premises Katowice DC. ERP Ledger is the accounting system in Katowice ERP Systems. Manifest Spooler is the batch export service in Katowice ERP Systems.

The Lodz Factory Systems group runs in the on-premises Lodz plant. Telemetry Relay is the outbound factory integration service in Lodz Factory Systems. Line Historian is the buffer for production counters in Lodz Factory Systems.

## Message paths

The warehouse-dispatch subscription delivers fulfillment commands to Warehouse Bridge. Warehouse Bridge sends pick and pack instructions to Warehouse Control. Scanner Broker publishes barcode scans to Warehouse Control. Warehouse Bridge publishes inventory deltas to stock-adjustments. Warehouse Bridge depends on vgw-northstar-hub for its private route into Azure. Traffic uses an outbound TLS session from the Warsaw bridge. The warehouse keeps working during a tunnel outage and replays confirmations in sequence after recovery.

Line Historian streams machine counters to Telemetry Relay. Telemetry Relay publishes normalized equipment readings to equipment-telemetry. The relay buffers eight hours of readings on local disk. A dashboard treats equipment readings older than five minutes as stale.

Warehouse Control sends completed shipment records to ERP Ledger. ERP Ledger sends settled order manifests to Manifest Spooler. Manifest Spooler uploads signed daily manifests to dispatch-evidence. Katowice reconciles manifests against ledger totals every morning at 06:30 Central European time. Operators keep unacknowledged exports for seven business days.
