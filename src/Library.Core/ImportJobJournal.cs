namespace Library.Core;

internal sealed class ImportJobJournal(Store store)
{
    public string Begin(string kind, string target, string phase)
    {
        using var c = store.Open();
        string id = Store.Scalar(c, "SELECT id FROM Job WHERE kind=$k AND target=$target",
            null, ("$k", kind), ("$target", target)) as string ?? Store.Id();
        using (var audit = c.BeginTransaction())
        {
            var previous = Store.Read(c, "SELECT state,phase,stagePath,outputPath,manifest,error FROM Job WHERE id=$id",
                r => new
                {
                    State = r.GetString(0), Phase = r.GetString(1), Stage = r.IsDBNull(2) ? null : r.GetString(2),
                    Output = r.IsDBNull(3) ? null : r.GetString(3), Manifest = r.IsDBNull(4) ? null : r.GetString(4),
                    Error = r.IsDBNull(5) ? null : r.GetString(5)
                }, audit, ("$id", id)).SingleOrDefault();
            if (previous != null) Tags.Audit(c, audit, "job-retry", id, previous);
            audit.Commit();
        }
        Store.Exec(c, """
            INSERT INTO Job(id,kind,target,state,phase,updatedUtc) VALUES($id,$k,$target,'running',$phase,$now)
            ON CONFLICT(kind,target) DO UPDATE SET state='running',phase=excluded.phase,error=NULL,updatedUtc=excluded.updatedUtc
            """, null, ("$id", id), ("$k", kind), ("$target", target), ("$phase", phase), ("$now", Store.Now()));
        return id;
    }

    public void Phase(string id, string phase, string stage, string output, string? manifest = null)
    {
        using var c = store.Open();
        Store.Exec(c, "UPDATE Job SET phase=$phase,stagePath=$stage,outputPath=$output,manifest=$manifest,updatedUtc=$now WHERE id=$id",
            null, ("$id", id), ("$phase", phase), ("$stage", stage), ("$output", output), ("$manifest", manifest), ("$now", Store.Now()));
    }

    public void Finish(string id, string state, string phase, string? error)
    {
        using var c = store.Open();
        Store.Exec(c, "UPDATE Job SET state=$state,phase=$phase,error=$error,updatedUtc=$now WHERE id=$id",
            null, ("$id", id), ("$state", state), ("$phase", phase), ("$error", error), ("$now", Store.Now()));
    }
}
