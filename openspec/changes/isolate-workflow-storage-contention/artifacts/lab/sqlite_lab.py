"""Disposable real-file experiment. Does SQLite exclusive ownership survive an attempted second writer and release after process death?
This uses Python's SQLite, not OrcaCore or Microsoft.Data.Sqlite. No existing database is accepted.
"""
import sqlite3,os,subprocess,sys,json
from pathlib import Path
def connect(path):
    db=sqlite3.connect(path,timeout=0.2,isolation_level=None)
    assert db.execute("pragma journal_mode=delete").fetchone()==("delete",)
    assert db.execute("pragma locking_mode=exclusive").fetchone()==("exclusive",)
    db.execute("pragma synchronous=full")
    db.execute("begin exclusive")
    db.execute("commit")
    return db
def write(db,version,epoch):
    db.execute("begin immediate")
    try:
        if db.execute("update head set v=v+1 where id=1 and v=? and epoch=?",(version,epoch)).rowcount!=1:
            db.rollback()
            return False
        db.execute("insert into fact values(1,?,?)",(version+1,bytes([version+1,255])))
        db.execute("insert into work values(1,?)",(version+1,))
        return True
    except Exception:
        db.rollback()
        raise
def verify(db,v):
    assert db.execute("pragma integrity_check").fetchone()==("ok",)
    assert db.execute("select v,epoch from head where id=1").fetchone()==(v,7)
    assert db.execute("select * from fact order by v").fetchall()==[(1,i,bytes([i,255])) for i in range(1,v+1)]
    assert db.execute("select * from work order by v").fetchall()==[(1,i) for i in range(1,v+1)]
if __name__=="__main__":
    if not __debug__:raise RuntimeError("Enable assertions")
    path=Path(sys.argv[1]).resolve()
    if len(sys.argv)==3:
        if sys.argv[2]=="other":
            try:connect(path)
            except sqlite3.OperationalError as e:
                assert e.sqlite_errorcode==sqlite3.SQLITE_BUSY
                print("SECOND OWNER",e.sqlite_errorname)
                sys.exit(0)
            raise RuntimeError("Unexpected second owner")
        db=connect(path)
        assert write(db,1,7)
        if sys.argv[2]=="after":db.commit()
        os._exit(31)
    path.parent.mkdir(parents=True,exist_ok=False)
    def child(arg):
        return subprocess.run([sys.executable,"-B",__file__,str(path),arg],timeout=10).returncode
    db=connect(path)
    db.executescript("""
    create table head(id integer primary key,v integer not null,epoch integer not null);
    create table fact(id integer,v integer,payload blob not null,primary key(id,v));
    create table work(id integer,v integer,primary key(id,v));
    insert into head values(1,0,7);
    """)
    assert write(db,0,7)
    db.commit()
    verify(db,1)
    assert child("other")==0
    db.close()
    for phase,v in [("before",1),("after",2)]:
        assert child(phase)==31
        db=connect(path)
        verify(db,v)
        assert not write(db,v,6)
        assert not write(db,v-1,7)
        verify(db,v)
        db.close()
        print("SQLite",sqlite3.sqlite_version,"exit",phase,"commit, verified version",v,"and exact fact, work, stale checks")
