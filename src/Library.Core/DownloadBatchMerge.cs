using System.Globalization;
using System.Text.Json;

namespace Library.Core;

public sealed partial class DownloadPipeline
{
    public async Task<string> MergeBatches(IEnumerable<string> batchIds,CancellationToken ct=default)
    {
        var ids=batchIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if(ids.Length<2)throw new ArgumentException("統合する取得期間を2件以上選択してください。",nameof(batchIds));

        var locked=new List<SemaphoreSlim>();
        string merged=Store.Id();
        try
        {
            foreach(string id in ids)
            {
                var gate=Gate(id);
                if(!await gate.WaitAsync(0,ct))throw new InvalidOperationException("実行中の取得工程が終わってから期間を統合してください。");
                locked.Add(gate);
            }

            await Write((c,t)=>
            {
                string selection=JsonSerializer.Serialize(ids);
                var batches=Store.Read(c,"""
                    SELECT * FROM DownloadBatch WHERE id IN (SELECT value FROM json_each($ids))
                    ORDER BY dateFrom,dateTo,id
                    """,Batch,t,("$ids",selection));
                if(batches.Count!=ids.Length)throw new KeyNotFoundException("取得工程がありません。");
                if(batches.Any(b=>b.State=="running"))throw new InvalidOperationException("実行中の取得工程が終わってから期間を統合してください。");
                string source=batches[0].IndexUrl;
                if(batches.Any(b=>b.IndexUrl!=source))throw new InvalidOperationException("同じ取得元の期間を選択してください。");

                static DateOnly ParseDate(string value)=>DateOnly.ParseExact(value,"yyyy-MM-dd",CultureInfo.InvariantCulture);
                var from=ParseDate(batches[0].DateFrom);
                var to=ParseDate(batches[0].DateTo);
                foreach(var batch in batches.Skip(1))
                {
                    if(ParseDate(batch.DateFrom).DayNumber-to.DayNumber>1)
                        throw new InvalidOperationException("重なっているか、連続している期間を選択してください。");
                    var end=ParseDate(batch.DateTo);
                    if(end>to)to=end;
                }

                bool crawlComplete=batches.All(b=>b.CrawlComplete);
                InsertBatch(c,t,merged,source,from,to,crawlComplete);
                Store.Exec(c,"""
                    WITH selected AS (SELECT value FROM json_each($ids))
                    INSERT OR IGNORE INTO DownloadMergedDiscovery(batchId,url,articleDate,title)
                    SELECT $merged,url,articleDate,title FROM (
                        SELECT url,COALESCE(articleDate,'') AS articleDate,title,0 AS inherited,rowid AS position
                        FROM DownloadDiscovery WHERE batchId IN selected
                        UNION ALL
                        SELECT url,articleDate,title,1,rowid
                        FROM DownloadMergedDiscovery WHERE batchId IN selected
                    ) ORDER BY inherited,position
                    """,t,("$ids",selection),("$merged",merged));

                // Keep a duplicate article's link selection, transfer and stage states from the same source entry.
                var entries=Store.Read(c,"""
                    WITH ranked AS (
                        SELECT e.id,ROW_NUMBER() OVER (PARTITION BY articleUrl ORDER BY
                            (COALESCE(p.state='complete',0) OR COALESCE(m.state='complete',0)) DESC,
                            (primaryManual+mirrorManual) DESC,
                            (primaryTransfer IS NOT NULL OR mirrorTransfer IS NOT NULL) DESC,
                            (sourceId IS NOT NULL) DESC,e.updatedUtc DESC,e.id) AS preference
                        FROM DownloadEntry e
                        LEFT JOIN DownloadTransfer p ON p.id=e.primaryTransfer
                        LEFT JOIN DownloadTransfer m ON m.id=e.mirrorTransfer
                        WHERE e.batchId IN (SELECT value FROM json_each($ids))
                    )
                    SELECT id FROM ranked WHERE preference=1
                    """,r=>r.GetString(0),t,("$ids",selection));
                foreach(string entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    Store.Exec(c,"""
                        INSERT INTO DownloadEntry(id,batchId,articleUrl,articleDate,title,sourceId,primaryUrl,mirrorUrl,
                            primaryManual,mirrorManual,primaryResolved,mirrorResolved,primaryTransfer,mirrorTransfer,state,error,createdUtc,updatedUtc)
                        SELECT $new,$merged,articleUrl,articleDate,title,sourceId,primaryUrl,mirrorUrl,
                            primaryManual,mirrorManual,primaryResolved,mirrorResolved,primaryTransfer,mirrorTransfer,state,error,createdUtc,updatedUtc
                        FROM DownloadEntry WHERE id=$entry;
                        INSERT INTO DownloadLink(id,entryId,channel,platform,url,label,current)
                        SELECT lower(hex(randomblob(16))),$new,channel,platform,url,label,current
                        FROM DownloadLink WHERE entryId=$entry ORDER BY rowid;
                        INSERT INTO DownloadStage(entryId,stage,state,error,updatedUtc)
                        SELECT $new,stage,state,error,updatedUtc FROM DownloadStage WHERE entryId=$entry;
                        INSERT INTO DownloadAttempt(entryId,channel,transferId,createdUtc)
                        SELECT $new,channel,transferId,createdUtc FROM DownloadAttempt WHERE entryId=$entry;
                        """,t,("$new",Store.Id()),("$merged",merged),("$entry",entry));
                }

                NormalizeEntries(c,t,merged,batches[0].DateFrom,to.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),ct);
                Tags.Audit(c,t,"download-merge-batches",merged,new{batches=ids,from,to,crawlComplete});
            },ct);
            return merged;
        }
        finally
        {
            foreach(var gate in locked)gate.Release();
        }
    }
}
