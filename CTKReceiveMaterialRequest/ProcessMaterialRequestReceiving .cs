using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;

namespace CTKReceiveMaterialRequest
{
    public class ProcessMaterialRequestReceiving : IPlugin
    {
        private const string EntityName = "ctkyelo_materialrequestlinereceiving";
        private const int ReceivedStatus = 573850006;

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(context.UserId);

            try
            {
                if (!string.Equals(context.PrimaryEntityName, EntityName, StringComparison.OrdinalIgnoreCase))
                    return;

                if (!string.Equals(context.MessageName, "Create", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(context.MessageName, "Update", StringComparison.OrdinalIgnoreCase))
                    return;

                if (!context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity target))
                    return;

                Entity preImage = null;
                if (context.MessageName.Equals("Update", StringComparison.OrdinalIgnoreCase) &&
                    context.PreEntityImages.Contains("PreImage"))
                {
                    preImage = context.PreEntityImages["PreImage"];
                }

                var fullReceiving = MergeTargetWithPreImage(target, preImage);

                var statusReason = fullReceiving.GetAttributeValue<OptionSetValue>("ctkyelo_linestatusreason")?.Value;
                if (statusReason != ReceivedStatus)
                    return;

                var mrLineRef = fullReceiving.GetAttributeValue<EntityReference>("ctkyelo_line");
                if (mrLineRef == null)
                    throw new InvalidPluginExecutionException("Material Request Line is required.");

                var mrLine = service.Retrieve(
                    "ctkyelo_line",
                    mrLineRef.Id,
                    new ColumnSet("ctkyelo_resource", "ctkyelo_totalcost", "ctkyelo_estimatedcost_base", "ctkyelo_primaryasset"));

                var bookableResourceRef = mrLine.GetAttributeValue<EntityReference>("ctkyelo_resource");

                decimal receivedQty = GetDecimalValue(fullReceiving, "ctkyelo_receivedquantity");

                var productRef = fullReceiving.GetAttributeValue<EntityReference>("ctkyelo_product");
                if (productRef == null)
                    throw new InvalidPluginExecutionException("Product is missing on Material Request Line Receiving.");

                var fromWarehouseRef = fullReceiving.GetAttributeValue<EntityReference>("ctkyelo_fromwarehouse");
                var toWarehouseRef = fullReceiving.GetAttributeValue<EntityReference>("ctkyelo_towarehouse");
                var workOrderRef = fullReceiving.GetAttributeValue<EntityReference>("ctkyelo_workorder");

                if (fromWarehouseRef == null || toWarehouseRef == null)
                    throw new InvalidPluginExecutionException("From Warehouse and To Warehouse are required.");

                var product = service.Retrieve(
                    "product",
                    productRef.Id,
                    new ColumnSet("defaultuomid", "name"));

                var uomRef = product.GetAttributeValue<EntityReference>("defaultuomid");
                if (uomRef == null)
                    throw new InvalidPluginExecutionException("Default Unit is missing on Product.");

                var header = new Entity("msdyn_inventoryadjustment");
                header["msdyn_warehouse"] = toWarehouseRef;
                header["msdyn_name"] = $"ERP Sync - {toWarehouseRef.Name} - {DateTime.UtcNow:yyyyMMddHHmmss}";


                //var inventoryTransfer = new Entity("msdyn_inventorytransfer");
                //inventoryTransfer["msdyn_sourcewarehouse"] = fromWarehouseRef;
                //inventoryTransfer["msdyn_destinationwarehouse"] = toWarehouseRef;
                //inventoryTransfer["ctk_materialrequestline"] = mrLineRef;
                //inventoryTransfer["msdyn_transfertime"] = DateTime.UtcNow;

                //if (bookableResourceRef != null)
                //    inventoryTransfer["msdyn_transferredbyresource"] = bookableResourceRef;

                var inventoryTransferId = service.Create(header);

                var adjustmentProduct = new Entity("msdyn_inventoryadjustmentproduct");
                adjustmentProduct["msdyn_product"] = productRef;
                adjustmentProduct["msdyn_quantity"] = Convert.ToDouble(receivedQty);
                adjustmentProduct["msdyn_unit"] = uomRef;
             //   adjustmentProduct["msdyn_inventorytransfer"] = new EntityReference("msdyn_inventorytransfer", inventoryTransferId);
                adjustmentProduct["msdyn_inventoryadjustment"] = new EntityReference("msdyn_inventoryadjustment", inventoryTransferId);

                var adjustmentProductId = service.Create(adjustmentProduct);

                if (workOrderRef != null)
                {
                    CreateWorkOrderProduct(service, tracing, mrLineRef, mrLine, productRef, product, workOrderRef, fromWarehouseRef, receivedQty);
                }

                tracing.Trace("Inventory Transfer created: " + inventoryTransferId);
                tracing.Trace("Inventory Adjustment Product created: " + adjustmentProductId);
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                tracing.Trace("Error in ProcessMaterialRequestReceiving plugin: " + ex);
                throw new InvalidPluginExecutionException("Error in ProcessMaterialRequestReceiving plugin: " + ex.Message, ex);
            }
        }

        private static void CreateWorkOrderProduct(
            IOrganizationService service,
            ITracingService tracing,
            EntityReference mrLineRef,
            Entity mrLine,
            EntityReference productRef,
            Entity product,
            EntityReference workOrderRef,
            EntityReference warehouseRef,
            decimal receivedQty)
        {
            var workOrder = service.Retrieve(
                "msdyn_workorder",
                workOrderRef.Id,
                new ColumnSet(
                    "msdyn_billingaccount",
                    "msdyn_primaryincidenttype",
                    "msdyn_pricelist"
                ));

            var qe = new QueryExpression("msdyn_fieldservicesetting")
            {
                ColumnSet = new ColumnSet(
                    "ctkyelo_defaultserviceaccount",
                    "ctk_yelomargin",
                    "ctk_customermargin"

                    ),
                TopCount = 1
            };

            var result = service.RetrieveMultiple(qe);
            var fsSetting = result.Entities[0];
            var defaultServiceAccount = fsSetting.GetAttributeValue<EntityReference>("ctkyelo_defaultserviceaccount");
            var billingAccount = workOrder.GetAttributeValue<EntityReference>("msdyn_billingaccount");
            decimal yeloMaring = fsSetting.GetAttributeValue<decimal>("ctk_yelomargin");
            decimal custMaring = fsSetting.GetAttributeValue<decimal>("ctk_customermargin");
            string productName = product.GetAttributeValue<string>("name");
            var priceList = product.GetAttributeValue<EntityReference>("pricelevelid");
            var defaultUnit = product.GetAttributeValue<EntityReference>("defaultuomid");
            var asset = product.GetAttributeValue<EntityReference>("ctkyelo_primaryasset");
            decimal totalCost = mrLine.GetAttributeValue<decimal>("ctkyelo_totalcost");
            //decimal estimatedCost = mrLine.GetAttributeValue<decimal>("ctkyelo_estimatedcost_base");


            var workOrderProduct = new Entity("msdyn_workorderproduct");
            workOrderProduct["msdyn_workorder"] = workOrderRef;
            workOrderProduct["msdyn_product"] = productRef;
            workOrderProduct["msdyn_name"] = productName ?? "Product";
            workOrderProduct["msdyn_quantity"] = Convert.ToDouble(receivedQty);
            workOrderProduct["msdyn_qtytobill"] = Convert.ToDouble(receivedQty);

            if (defaultServiceAccount.Id == billingAccount.Id)
            {
                decimal unitAmount = totalCost * yeloMaring;
                workOrderProduct["msdyn_unitamount"] = new Money((decimal)unitAmount);
                workOrderProduct["msdyn_subtotal"] = new Money((decimal)unitAmount * (decimal)receivedQty);
                workOrderProduct["msdyn_totalamount"] = new Money((decimal)unitAmount * (decimal)receivedQty);
                workOrderProduct["msdyn_totalcost"] = new Money(totalCost * receivedQty);
                workOrderProduct["msdyn_unitcost"] = new Money(totalCost);
            }
            else
            {
                decimal unitAmount = totalCost * custMaring;
                workOrderProduct["msdyn_unitamount"] = new Money((decimal)unitAmount);
                workOrderProduct["msdyn_subtotal"] = new Money((decimal)unitAmount * (decimal)receivedQty);
                workOrderProduct["msdyn_totalamount"] = new Money((decimal)unitAmount * (decimal)receivedQty);
                workOrderProduct["msdyn_totalcost"] = new Money(totalCost * receivedQty);
                workOrderProduct["msdyn_unitcost"] = new Money(totalCost);
            }

            workOrderProduct["msdyn_warehouse"] = warehouseRef;

            if (priceList != null)
                workOrderProduct["msdyn_pricelist"] = priceList;

            if (asset != null)
                workOrderProduct["msdyn_customerasset"] = asset;

            workOrderProduct["ctkyelo_line"] = mrLineRef;
            Guid workOrderProductId = service.Create(workOrderProduct);

        }


        private static Entity MergeTargetWithPreImage(Entity target, Entity preImage)
        {
            var merged = new Entity(target.LogicalName);

            if (preImage != null)
            {
                foreach (var attr in preImage.Attributes)
                {
                    merged[attr.Key] = attr.Value;
                }
            }

            foreach (var attr in target.Attributes)
            {
                merged[attr.Key] = attr.Value;
            }

            merged.Id = target.Id;
            return merged;
        }

        private static decimal GetDecimalValue(Entity entity, string attributeName)
        {
            if (!entity.Attributes.Contains(attributeName) || entity[attributeName] == null)
                return 0m;

            var rawValue = entity[attributeName];

            if (rawValue is decimal dec) return dec;
            if (rawValue is double dbl) return (decimal)dbl;
            if (rawValue is int i) return i;
            if (rawValue is Money money) return money.Value;

            throw new InvalidPluginExecutionException(
                $"{attributeName} unexpected type: {rawValue.GetType().FullName}");
        }
    }
}